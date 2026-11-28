#!/usr/bin/env bash
# tests/sshd/gss_client.sh <service@host> [delegate] - get sshtest's ticket from the
# fixture KDC into a private cache, then run gss_client.py on stdin/stdout.
# Run from Windows with:  wsl.exe -e bash tests/sshd/gss_client.sh host@127.0.0.1
# For the container fixture, pass host@<fixture address> instead.
set -euo pipefail
cd "$(dirname "$0")"
KRB="$PWD/out/krb5"
export KRB5_CONFIG="$KRB/krb5.conf"
export KRB5CCNAME="FILE:$KRB/ccache.$$"
trap 'rm -f "$KRB/ccache.$$"' EXIT
kinit sshtest <"$PWD/out/password" >/dev/null
python3 gss_client.py "$@"
