#!/usr/bin/env python3
"""tests/sshd/gss_client.py - the client side of one Kerberos GSS-API context,
for LiveTests (KerberosContextOverWsl). Run through gss_client.sh, which gets
the ticket first.

One request per line on stdin, one answer per line on stdout:
  step <base64|->   ->  <base64|-> <1|0>   output token, context complete
  mic <base64>      ->  <base64>           GSS_GetMIC over the data
Any GSS-API error answers 'error <text>'.
"""
import base64
import sys

import gssapi

target = gssapi.Name(sys.argv[1], gssapi.NameType.hostbased_service)
flags = gssapi.RequirementFlag.mutual_authentication | gssapi.RequirementFlag.integrity
if sys.argv[2:] == ["delegate"]:
    flags |= gssapi.RequirementFlag.delegate_to_peer
context = gssapi.SecurityContext(name=target, mech=gssapi.MechType.kerberos, flags=flags, usage="initiate")

for line in sys.stdin:
    command, argument = line.split()
    data = None if argument == "-" else base64.b64decode(argument)
    try:
        if command == "step":
            token = context.step(data) or b""
            print(base64.b64encode(token).decode() or "-", int(context.complete), flush=True)
        elif command == "mic":
            print(base64.b64encode(context.get_signature(data)).decode(), flush=True)
        else:
            print("error unknown command", command, flush=True)
    except gssapi.exceptions.GSSError as error:
        print("error", " ".join(str(error).split()), flush=True)
