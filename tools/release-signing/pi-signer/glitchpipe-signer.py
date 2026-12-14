#!/usr/bin/env python3
"""glitchpipe-signer: signs GlitchPipe releases that have no signature yet.

Runs from a systemd timer on the signing machine (TOOLING.md, Signing a
release). For each release on Forgejo whose tag is YYMMDD.N, not older than
the state folder's min-tag, with Ssh.App-<tag>.exe and its .sha256 but no
.sig: it downloads the exe, checks it against the .sha256, signs it with the
key in the state folder (ECDSA P-256 over the exe's SHA-256, DER, base64: what
sign-release.ps1 writes and the app's UpdateSignature checks), verifies the
signature, and uploads Ssh.App-<tag>.exe.sig.

It refuses to sign with a key whose public half is not the one built into the
app (EXPECTED_PUBLIC_KEY, src/Ssh.App/UpdateKey.cs). Only the standard library
and the openssl command are used.

    glitchpipe-signer.py              sign what is unsigned
    glitchpipe-signer.py --dry-run    say what would be signed; sign nothing
    glitchpipe-signer.py --key K --sign-file F
                                      write F.sig with key K (a test of the
                                      signing alone; no network)
"""

import argparse
import base64
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import urllib.error
import urllib.request
import uuid

API = "https://scm.safehex.se/api/v1/repos/bmr/shh"
STATE = os.environ.get("STATE_DIRECTORY", "/var/lib/glitchpipe-signer")
KEY = os.path.join(STATE, "glitchpipe-update.key")
TOKEN = os.path.join(STATE, "token")
MIN_TAG = os.path.join(STATE, "min-tag")

# The public key in src/Ssh.App/UpdateKey.cs (made 2026-12-14).
EXPECTED_PUBLIC_KEY = (
    "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEr8lBjL3H3r6yrklmxkyaoz/vTK8E/tlUXm9THE8x"
    "YmEjYRuuK9G9gr9nWaFUvKq9mh9LrAvXbU6VhLiljQ7y/Q=="
)

TAG = re.compile(r"^(\d{6})\.(\d+)$")


def log(message):
    print(message, flush=True)


def tag_key(tag):
    match = TAG.match(tag or "")
    return (int(match.group(1)), int(match.group(2))) if match else None


def get(url, token=None, raw=False):
    request = urllib.request.Request(url, headers={"Accept": "application/json"})
    if token:
        request.add_header("Authorization", "token " + token)
    with urllib.request.urlopen(request, timeout=300) as response:
        data = response.read()
    return data if raw else json.loads(data)


def openssl(*args, data=None):
    result = subprocess.run(["openssl", *args], input=data, capture_output=True, check=False)
    if result.returncode != 0:
        raise RuntimeError("openssl " + " ".join(args[:2]) + ": " + result.stderr.decode(errors="replace").strip())
    return result.stdout


def public_key_of(key_path):
    """The key's public half as base64 SubjectPublicKeyInfo, as UpdateKey.cs holds it."""
    der = openssl("pkey", "-in", key_path, "-pubout", "-outform", "DER")
    return base64.b64encode(der).decode()


def sign_file(key_path, file_path):
    """Base64 DER ECDSA signature over the file's SHA-256, checked before it is returned."""
    signature = openssl("dgst", "-sha256", "-sign", key_path, file_path)
    with tempfile.TemporaryDirectory() as folder:
        sig_path = os.path.join(folder, "sig.der")
        pub_path = os.path.join(folder, "pub.pem")
        with open(sig_path, "wb") as out:
            out.write(signature)
        with open(pub_path, "wb") as out:
            out.write(openssl("pkey", "-in", key_path, "-pubout"))
        openssl("dgst", "-sha256", "-verify", pub_path, "-signature", sig_path, file_path)
    return base64.b64encode(signature).decode()


def upload(release_id, name, body, token):
    boundary = uuid.uuid4().hex
    payload = (
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="attachment"; filename="{name}"\r\n'
        "Content-Type: application/octet-stream\r\n\r\n"
    ).encode() + body + f"\r\n--{boundary}--\r\n".encode()
    request = urllib.request.Request(
        f"{API}/releases/{release_id}/assets?name={name}",
        data=payload,
        method="POST",
        headers={
            "Authorization": "token " + token,
            "Content-Type": "multipart/form-data; boundary=" + boundary,
            "Accept": "application/json",
        },
    )
    with urllib.request.urlopen(request, timeout=120) as response:
        if response.status not in (200, 201):
            raise RuntimeError(f"upload of {name}: HTTP {response.status}")


def read(path):
    with open(path, encoding="utf-8") as source:
        return source.read().strip()


def run(dry_run):
    if public_key_of(KEY) != EXPECTED_PUBLIC_KEY:
        raise RuntimeError(f"{KEY} is not the key built into the app (UpdateKey.cs); signing nothing")

    min_tag = read(MIN_TAG) if os.path.exists(MIN_TAG) else "000000.1"
    floor = tag_key(min_tag)
    if floor is None:
        raise RuntimeError(f"{MIN_TAG} holds {min_tag!r}, not YYMMDD.N")

    token = None if dry_run else read(TOKEN)
    releases = get(f"{API}/releases?limit=50")
    failures = 0
    for release in releases:
        tag = release.get("tag_name", "")
        key = tag_key(tag)
        if key is None or key < floor or release.get("draft"):
            continue

        assets = {asset["name"]: asset for asset in release.get("assets", [])}
        exe_name = f"Ssh.App-{tag}.exe"
        if f"{exe_name}.sig" in assets:
            continue
        if exe_name not in assets or f"{exe_name}.sha256" not in assets:
            log(f"{tag}: waiting for {exe_name} and its .sha256")
            continue
        if dry_run:
            log(f"{tag}: would sign {exe_name}")
            continue

        try:
            with tempfile.TemporaryDirectory() as folder:
                exe_path = os.path.join(folder, exe_name)
                with open(exe_path, "wb") as out:
                    out.write(get(assets[exe_name]["browser_download_url"], raw=True))
                expected = get(assets[f"{exe_name}.sha256"]["browser_download_url"], raw=True).decode().split()[0].lower()
                with open(exe_path, "rb") as source:
                    actual = hashlib.sha256(source.read()).hexdigest()
                if actual != expected:
                    raise RuntimeError(f"{exe_name} is {actual} but its .sha256 says {expected}")
                signature = sign_file(KEY, exe_path)
            upload(release["id"], f"{exe_name}.sig", signature.encode(), token)
            log(f"{tag}: signed {exe_name} (sha256 {actual})")
        except (RuntimeError, OSError, urllib.error.URLError) as error:
            failures += 1
            log(f"{tag}: not signed: {error}")
    return 1 if failures else 0


def main():
    parser = argparse.ArgumentParser(description="Sign GlitchPipe releases that have no .sig.")
    parser.add_argument("--dry-run", action="store_true", help="say what would be signed; sign nothing")
    parser.add_argument("--key", help="with --sign-file: the key to sign with")
    parser.add_argument("--sign-file", help="write <file>.sig with --key; no network")
    args = parser.parse_args()
    if args.sign_file:
        if not args.key:
            parser.error("--sign-file needs --key")
        with open(args.sign_file + ".sig", "w", encoding="utf-8") as out:
            out.write(sign_file(args.key, args.sign_file))
        log(f"wrote {args.sign_file}.sig")
        return 0
    try:
        return run(args.dry_run)
    except (RuntimeError, OSError, urllib.error.URLError) as error:
        log(f"not run: {error}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
