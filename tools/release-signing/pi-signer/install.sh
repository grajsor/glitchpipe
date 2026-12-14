#!/bin/sh
# install.sh - installs glitchpipe-signer on the signing machine (run with sudo
# from this folder). The key and the token are copied by the user, not here.
set -eu
cd "$(dirname "$0")"
id glsigner >/dev/null 2>&1 || useradd --system --home-dir /nonexistent --no-create-home --shell /usr/sbin/nologin glsigner
install -d -m 0755 /opt/glitchpipe-signer
install -m 0755 glitchpipe-signer.py /opt/glitchpipe-signer/glitchpipe-signer.py
install -m 0644 glitchpipe-signer.service glitchpipe-signer.timer /etc/systemd/system/
install -d -o glsigner -g glsigner -m 0700 /var/lib/glitchpipe-signer
[ -f /var/lib/glitchpipe-signer/min-tag ] || { echo 261214.1 > /var/lib/glitchpipe-signer/min-tag; chown glsigner:glsigner /var/lib/glitchpipe-signer/min-tag; }
systemctl daemon-reload
echo "installed; the timer starts once the key and the token are in /var/lib/glitchpipe-signer:"
echo "  systemctl enable --now glitchpipe-signer.timer"
