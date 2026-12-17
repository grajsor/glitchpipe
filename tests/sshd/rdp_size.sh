#!/usr/bin/env bash
# tests/sshd/rdp_size.sh - print WIDTHxHEIGHT of the sshtest xrdp X display an
# RDP client is attached to, else of sshtest's newest one.
#
# xrdp's session policy may start a new display when a client reconnects at
# another size, so "newest" is the one the latest connection uses. Two logins
# a second apart can also leave a second display nobody uses (gate 678 on the
# build laptop): it was newest, and every probe read its size. So a display
# xrdp is connected to wins: xrdp's connection to xrdp_display_N shows in
# /proc/net/unix with that path in state 03 (connected), the listener alone
# in 01. Prints nothing when there is no sshtest display.
set -euo pipefail

. "$(dirname "${BASH_SOURCE[0]}")/rdp_display.sh"

[[ -n $display ]] || exit 0

if [[ $(id -un) == sshtest ]]; then
  DISPLAY="$display" XAUTHORITY=/home/sshtest/.Xauthority xdpyinfo 2>/dev/null |
    awk '/dimensions:/{print $2}' || true
else
  sudo -u sshtest env DISPLAY="$display" XAUTHORITY=/home/sshtest/.Xauthority xdpyinfo 2>/dev/null |
    awk '/dimensions:/{print $2}' || true
fi
