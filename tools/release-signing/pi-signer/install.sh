#!/bin/sh
# install.sh - installs glitchpipe-signer on the signing machine (run with sudo
# from this folder). The key and the token are copied by the user, not here.
# With runner-trigger.pub beside it (the CI runner's pi_trigger public key),
# the user gltrigger gets that key, locked to trigger.sh.
set -eu
cd "$(dirname "$0")"
id glsigner >/dev/null 2>&1 || useradd --system --home-dir /nonexistent --no-create-home --shell /usr/sbin/nologin glsigner
install -d -m 0755 /opt/glitchpipe-signer
install -m 0755 glitchpipe-signer.py trigger.sh /opt/glitchpipe-signer/
install -m 0644 glitchpipe-signer.service glitchpipe-signer.timer glitchpipe-signer.path /etc/systemd/system/
# The trigger: CI's key may only drop a request file named after a tag and its exe's SHA-256.
id gltrigger >/dev/null 2>&1 || useradd --system --home-dir /var/lib/glitchpipe-trigger --no-create-home --shell /bin/sh gltrigger
install -d -o root -g root -m 0755 /var/lib/glitchpipe-trigger
# The signer takes the requests out itself, so its group may write there.
install -d -o gltrigger -g glsigner -m 0770 /var/lib/glitchpipe-trigger/requests
install -d -o gltrigger -g gltrigger -m 0700 /var/lib/glitchpipe-trigger/.ssh
if [ -f runner-trigger.pub ]; then
    printf 'command="/opt/glitchpipe-signer/trigger.sh",restrict %s\n' "$(cat runner-trigger.pub)" > /var/lib/glitchpipe-trigger/.ssh/authorized_keys
    chown gltrigger:gltrigger /var/lib/glitchpipe-trigger/.ssh/authorized_keys
    chmod 0600 /var/lib/glitchpipe-trigger/.ssh/authorized_keys
fi
install -d -o glsigner -g glsigner -m 0700 /var/lib/glitchpipe-signer
[ -f /var/lib/glitchpipe-signer/min-tag ] || { echo 261214.1 > /var/lib/glitchpipe-signer/min-tag; chown glsigner:glsigner /var/lib/glitchpipe-signer/min-tag; }
systemctl daemon-reload
if [ -f /var/lib/glitchpipe-signer/glitchpipe-update.key ]; then
    systemctl enable --now glitchpipe-signer.timer glitchpipe-signer.path
    systemctl restart glitchpipe-signer.timer
    echo "installed and running: the path unit signs on CI's trigger, the timer hourly"
else
    echo "installed; once the key and the token are in /var/lib/glitchpipe-signer:"
    echo "  systemctl enable --now glitchpipe-signer.timer glitchpipe-signer.path"
fi
