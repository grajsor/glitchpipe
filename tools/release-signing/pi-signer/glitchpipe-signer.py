#!/usr/bin/env python3
"""glitchpipe-signer: signs GlitchPipe releases that have no signature yet.

Runs on the signing machine when CI tells it of a release, and hourly from a
systemd timer (TOOLING.md, Signing a release). For each release on Forgejo
whose tag is YYMMDD.N, not older than the state folder's min-tag, with
an exe (GlitchPipe-<tag>.exe, and the same file under its old name
Ssh.App-<tag>.exe) and its .sha256 but no .sig: it downloads the exe, checks
that its SHA-256 is the one CI told it over ssh, signs it with the key in the
state folder (ECDSA P-256 over the exe's SHA-256, DER, base64: what
sign-release.ps1 writes and the app's UpdateSignature checks), verifies the
signature, and uploads it as the exe's name with .sig. Each name is done on
its own, so that every exe on the page was looked at itself.

What stands on the release's page is never enough: whoever can write there is
not CI. trigger.sh leaves an empty file <tag>_<sha256> in the requests folder;
this program takes them, and remembers in releases.json what it was told and
what it has signed. A tag is signed for one exe only, ever.

It refuses to sign with a key whose public half is not built into the app
(PUBLIC_KEYS, src/Ssh.App/UpdateKey.cs). Only the standard library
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
RELEASES = os.path.join(STATE, "releases.json")
REQUESTS = "/var/lib/glitchpipe-trigger/requests"

# The public keys in src/Ssh.App/UpdateKey.cs.
PUBLIC_KEYS = (
    # made 2026-12-14
    "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEr8lBjL3H3r6yrklmxkyaoz/vTK8E/tlUXm9THE8x"
    "YmEjYRuuK9G9gr9nWaFUvKq9mh9LrAvXbU6VhLiljQ7y/Q==",
)

TAG = re.compile(r"^(\d{6})\.(\d+)$", re.ASCII)
REQUEST = re.compile(r"^(\d{6}\.\d{1,5})_([0-9a-f]{64})$", re.ASCII)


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


def remembered():
    """What CI told of ({"told": {tag: sha256}}) and what was signed ({"signed": {tag: sha256}})."""
    try:
        known = json.loads(read(RELEASES)) if os.path.exists(RELEASES) else {}
        return {"told": dict(known.get("told", {})), "signed": dict(known.get("signed", {}))}
    except (ValueError, TypeError, AttributeError) as error:
        raise RuntimeError(
            f"{RELEASES} is damaged ({error}); signing nothing. Repair it, then: "
            "systemctl reset-failed glitchpipe-signer.service && systemctl restart glitchpipe-signer.path"
        ) from error


def remember(known):
    """Written whole beside the old one and moved over it, so that a cut leaves one of the two."""
    with open(RELEASES + ".new", "w", encoding="utf-8") as out:
        json.dump(known, out, indent=1, sort_keys=True)
        out.flush()
        os.fsync(out.fileno())
    os.replace(RELEASES + ".new", RELEASES)


def take_requests(known):
    """Moves CI's requests into what is remembered. Every file goes, or systemd would start this again at once."""
    names = sorted(os.listdir(REQUESTS), key=lambda name: os.lstat(os.path.join(REQUESTS, name)).st_mtime_ns)
    refused = 0
    for name in names:
        match = REQUEST.match(name)
        if not match:
            log(f"not a request: {name!r}")
            continue
        tag, told = match.groups()
        signed = known["signed"].get(tag)
        if signed and signed != told:
            refused += 1
            log(f"{tag}: refused: it was signed as {signed} and is now said to be {told}; a changed release needs a new number")
            continue
        known["told"][tag] = told
        log(f"{tag}: CI says {told}")
    try:
        if names:
            remember(known)
    finally:
        for name in names:
            os.unlink(os.path.join(REQUESTS, name))
    return refused


def run(dry_run):
    known = remembered()
    # Before anything else can fail: a request that stays starts this again at once.
    failures = 0 if dry_run else take_requests(known)
    if public_key_of(KEY) not in PUBLIC_KEYS:
        raise RuntimeError(f"{KEY} is not the key built into the app (UpdateKey.cs); signing nothing")

    min_tag = read(MIN_TAG) if os.path.exists(MIN_TAG) else "000000.1"
    floor = tag_key(min_tag)
    if floor is None:
        raise RuntimeError(f"{MIN_TAG} holds {min_tag!r}, not YYMMDD.N")

    token = None if dry_run else read(TOKEN)
    releases = get(f"{API}/releases?limit=50")
    for release in releases:
        tag = release.get("tag_name", "")
        key = tag_key(tag)
        if key is None or key < floor or release.get("draft"):
            continue

        assets = {asset["name"]: asset for asset in release.get("assets", [])}
        # CI attaches the old name last (gate.sh): without it the release is not whole yet.
        last = f"Ssh.App-{tag}.exe"
        unsigned = [
            name
            for name in (f"GlitchPipe-{tag}.exe", last)
            if f"{name}.sig" not in assets and (name == last or (name in assets and f"{name}.sha256" in assets))
        ]
        if not unsigned:
            continue
        if last not in assets or f"{last}.sha256" not in assets:
            log(f"{tag}: waiting for {last} and its .sha256")
            continue
        told = known["signed"].get(tag) or known["told"].get(tag)
        if not told:
            log(f"{tag}: not signed: CI has not said which file it built (ssh signer '<tag> <sha256>', TOOLING.md)")
            continue
        if dry_run:
            log(f"{tag}: would sign {' and '.join(unsigned)} if the SHA-256 is {told}")
            continue

        for exe_name in unsigned:
            try:
                with tempfile.TemporaryDirectory() as folder:
                    exe_path = os.path.join(folder, exe_name)
                    with open(exe_path, "wb") as out:
                        out.write(get(assets[exe_name]["browser_download_url"], raw=True))
                    expected = get(assets[f"{exe_name}.sha256"]["browser_download_url"], raw=True).decode().split()[0].lower()
                    with open(exe_path, "rb") as source:
                        actual = hashlib.sha256(source.read()).hexdigest()
                    if actual != told:
                        raise RuntimeError(f"{exe_name} is {actual} but CI built {told}")
                    if actual != expected:
                        raise RuntimeError(f"{exe_name} is {actual} but its .sha256 says {expected}")
                    known["signed"][tag] = actual
                    known["told"].pop(tag, None)
                    remember(known)
                    signature = sign_file(KEY, exe_path)
                upload(release["id"], f"{exe_name}.sig", signature.encode(), token)
                log(f"{tag}: signed {exe_name} (sha256 {actual})")
            except (RuntimeError, OSError, ValueError, IndexError, urllib.error.URLError) as error:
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
    except (RuntimeError, OSError, ValueError, IndexError, urllib.error.URLError) as error:
        log(f"not run: {error}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
