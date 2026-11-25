#!/usr/bin/env bash
# tests/sshd/ssh_kill.sh - kill every sshd session owned by sshtest.
#
# OpenSSH >= 9.8 names the session child "sshd-session: sshtest@notty" (its
# root-owned parent is "sshd-session: sshtest [priv]"); older versions call it
# "sshd: sshtest@notty". Only the unprivileged child belongs to sshtest, so
# pkill -u matches exactly it; the [priv] parent exits with its child. The
# listeners (root-owned, no sshtest in the title) are not touched.
set -euo pipefail

sudo pkill -u sshtest -f '^sshd(-session)?: sshtest' || true
echo killed
