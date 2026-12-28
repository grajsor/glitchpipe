#!/bin/sh
# install.sh - the Forgejo runner on the CI container (the CI box), as root.
# Idempotent: run it again after changing anything in ci/runner/.
#
#   scp ci/runner/* root@<the CI box>:/root/shh-ci/ && ssh root@<the CI box> sh /root/shh-ci/install.sh
#
# The files, not the folder: scp -r puts it inside a /root/shh-ci that is there,
# and the old scripts would be installed again.
#
# The runner is only an SSH gateway to the build VM: jobs run as the
# unprivileged user "runner" on this container (host executor, label
# build-vm:host) and never touch the test fixture under /srv/shh.
#
# The runner's identity comes from the repo's Settings > Actions > Runners >
# Create new runner, which shows a UUID and a token. Put them, once, in
#   /etc/forgejo-runner/uuid    (the UUID; not secret)
#   /etc/forgejo-runner/token   (the token; root only, mode 600)
# and run this script again. systemd hands the token to the service as a
# credential; it is never in the runner's own files.
#
# A change of the scripts alone needs no restart, as every step reads its script
# anew. The runner is restarted only for a new program, configuration, unit or
# token, and never while a job runs: that would end it.
set -eu

VERSION=13.3.0
# Of that release's linux-amd64 file, from its .sha256: change the two together.
SHA256=29c95bf65db9444abdd08851c46c26fd81fc6849033d2b055cadcedb1014c5de
BIN=/usr/local/bin/forgejo-runner
HOME_DIR=/var/lib/forgejo-runner
ETC=/etc/forgejo-runner
LIB=/usr/local/lib/shh-ci
HERE=$(cd "$(dirname "$0")" && pwd)
. "$HERE/infra.sh"

apt-get update -q >/dev/null
apt-get install -y -q git curl jq openssh-client nodejs >/dev/null

if ! id runner >/dev/null 2>&1; then
    useradd --system --home-dir "$HOME_DIR" --create-home --shell /bin/sh runner
fi

if ! "$BIN" --version 2>/dev/null | grep -q "$VERSION"; then
    tmp=$(mktemp -d)
    url="https://code.forgejo.org/forgejo/runner/releases/download/v$VERSION/forgejo-runner-$VERSION-linux-amd64"
    curl -fsSL -o "$tmp/forgejo-runner-$VERSION-linux-amd64" "$url"
    printf '%s  %s\n' "$SHA256" "$tmp/forgejo-runner-$VERSION-linux-amd64" | sha256sum -c -
    install -m 755 "$tmp/forgejo-runner-$VERSION-linux-amd64" "$BIN"
    rm -rf "$tmp"
fi

install -d -o runner -g runner -m 700 "$HOME_DIR" "$HOME_DIR/.ssh" "$HOME_DIR/work"
install -d -o root -g root -m 700 "$ETC"

# The VM login: runner's own key, and the VM's host key pinned from the repo.
if [ ! -f "$HOME_DIR/.ssh/id_ed25519" ]; then
    su runner -c "ssh-keygen -q -t ed25519 -N '' -C 'shh-ci-runner' -f $HOME_DIR/.ssh/id_ed25519"
fi
# The signing Pi's trigger: a key of its own, which the Pi locks to dropping a
# request file named after a tag and its exe's SHA-256 (tools/release-signing/pi-signer/trigger.sh).
if [ ! -f "$HOME_DIR/.ssh/pi_trigger" ]; then
    su runner -c "ssh-keygen -q -t ed25519 -N '' -C 'shh-ci-pi-trigger' -f $HOME_DIR/.ssh/pi_trigger"
fi
cat > "$HOME_DIR/.ssh/config" <<EOF
Host signer
    HostName $SIGNER_HOST
    User $SIGNER_TRIGGER_USER
    IdentityFile ~/.ssh/pi_trigger
    IdentitiesOnly yes
    BatchMode yes
    StrictHostKeyChecking yes
    ConnectTimeout 10

Host build-vm
    HostName $BUILD_VM_HOST
    User $BUILD_VM_USER
    IdentityFile ~/.ssh/id_ed25519
    IdentitiesOnly yes
    BatchMode yes
    StrictHostKeyChecking yes
    ConnectTimeout 15
    ServerAliveInterval 30
EOF
# The old build VM, for a run whose machine input is vm (gate.sh, focus.sh).
if [ -n "${OLD_BUILD_VM_HOST:-}" ]; then
    cat >> "$HOME_DIR/.ssh/config" <<EOF

Host old-vm
    HostName $OLD_BUILD_VM_HOST
    User $OLD_BUILD_VM_USER
    IdentityFile ~/.ssh/id_ed25519
    IdentitiesOnly yes
    BatchMode yes
    StrictHostKeyChecking yes
    ConnectTimeout 15
    ServerAliveInterval 30
EOF
fi
{
    printf '%s %s\n' "$BUILD_VM_HOST" "$BUILD_VM_HOSTKEY"
    printf '%s %s\n' "$SIGNER_HOST" "$SIGNER_HOSTKEY"
    [ -z "${OLD_BUILD_VM_HOST:-}" ] || printf '%s %s\n' "$OLD_BUILD_VM_HOST" "$OLD_BUILD_VM_HOSTKEY"
} > "$HOME_DIR/.ssh/known_hosts"
chown runner:runner "$HOME_DIR/.ssh/known_hosts"
chmod 644 "$HOME_DIR/.ssh/known_hosts"
chown runner:runner "$HOME_DIR/.ssh/config"
chmod 600 "$HOME_DIR/.ssh/config"

# The job's steps run this copy, not one from the repository, so a branch under
# test brings no steps of its own. Its workflow file could: only who may push, or
# approve a run, starts one (TOOLING.md "CI").
install -d -m 755 "$LIB"
for script in gate.sh focus.sh follow.sh infra.sh release-notes.sh github-release.sh; do
    if [ -f "$HERE/$script" ]; then
        install -m 755 "$HERE/$script" "$LIB/$script"
    fi
done

UNIT=/etc/systemd/system/forgejo-runner.service
install -m 644 "$HERE/forgejo-runner.service" "$UNIT"
systemctl daemon-reload
if [ -s "$ETC/uuid" ] && [ -s "$ETC/token" ]; then
    chmod 600 "$ETC/token"
    sed "s/@UUID@/$(tr -d ' \r\n' < "$ETC/uuid")/" "$HERE/config.yml" > "$HOME_DIR/config.yml"
    chown runner:runner "$HOME_DIR/config.yml"
    chmod 644 "$HOME_DIR/config.yml"
    systemctl enable forgejo-runner >/dev/null 2>&1
    # What the running one was started with; a job is a child process of it.
    now=$(sha256sum "$BIN" "$HOME_DIR/config.yml" "$UNIT" "$ETC/token" | sha256sum)
    pid=$(systemctl show -p MainPID --value forgejo-runner)
    if [ "${pid:-0}" != 0 ] && [ "$(cat "$ETC/started-with" 2>/dev/null)" = "$now" ]; then
        echo "runner: active, nothing that needs a restart"
    elif [ "${pid:-0}" != 0 ] && [ -n "$(cat "/proc/$pid/task/"*/children 2>/dev/null)" ]; then
        echo "runner: a job is running, so it was NOT restarted: run this again when the job has ended"
    else
        systemctl restart forgejo-runner
        printf '%s\n' "$now" > "$ETC/started-with"
        echo "runner: $(systemctl is-active forgejo-runner)"
    fi
else
    echo "no runner identity yet: put the UUID in $ETC/uuid and the token in $ETC/token, then run this again."
fi
printf '%s\n' 'VM key (in C:\ProgramData\ssh\administrators_authorized_keys on the VM):'
cat "$HOME_DIR/.ssh/id_ed25519.pub"
printf '%s\n' 'Pi trigger key (runner-trigger.pub for tools/release-signing/pi-signer/install.sh):'
cat "$HOME_DIR/.ssh/pi_trigger.pub"
