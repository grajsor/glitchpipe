#!/usr/bin/env bash
# ubuntu.sh - a fresh Ubuntu in WSL as tests/sshd/up.sh wants it, on GitHub's
# machines. Run as root. An image of the result is kept, so no key or password
# may be made here: that is up.sh's work.
set -eux
cd "$(dirname "$0")/../.."
# An ordinary user with sudo, as on the build laptop: up.sh treats root differently.
id tester 2>/dev/null || useradd -m -s /bin/bash -u 1000 tester || useradd -m -s /bin/bash tester
echo 'tester ALL=(ALL) NOPASSWD: ALL' >/etc/sudoers.d/tester
chmod 440 /etc/sudoers.d/tester
printf '[boot]\nsystemd=true\n[user]\ndefault=tester\n' >/etc/wsl.conf
systemctl mask apt-daily.timer apt-daily-upgrade.timer apt-daily.service apt-daily-upgrade.service unattended-upgrades.service || true
echo 'DPkg::Lock::Timeout "300";' >/etc/apt/apt.conf.d/99tester
# The packages up.sh would install, by its own list.
packages=$(sed -n 's/^for p in \(openssh-server.*\); do$/\1/p' tests/sshd/up.sh)
test -n "$packages"
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
# shellcheck disable=SC2086
apt-get install -y -qq $packages
apt-get clean
# up.sh switches the packaged sshd off only when it installed it itself.
systemctl disable ssh.socket ssh.service || true
