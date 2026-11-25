#!/usr/bin/env bash
# tests/sshd/rdp_size.sh - print WIDTHxHEIGHT of sshtest's newest xrdp X display.
#
# xrdp's session policy may start a new display when a client reconnects at
# another size, so "newest" is the one the latest connection uses. Prints
# nothing when there is no sshtest display.
set -euo pipefail

display=""

# The normal case: a filesystem X11 socket.
while IFS= read -r candidate; do
  [[ -n $candidate ]] || continue
  [[ $(stat -c '%U' "$candidate" 2>/dev/null || true) == sshtest ]] || continue
  display=":${candidate##*X}"
  break
done < <(ls -1t /tmp/.X11-unix/X1[0-9]* 2>/dev/null || true)

# After WSLg's read-only /tmp/.X11-unix was replaced, xorgxrdp can fall back to
# a Linux abstract socket (no file under /tmp/.X11-unix). xrdp-sesman's own
# display socket names the number in that case. Its directory is 2750
# sshtest:root, so a listing as another user needs sudo.
if [[ -z $display ]]; then
  displays=()
  if [[ $(id -un) == sshtest ]]; then
    mapfile -t displays < <(ls -1t /run/xrdp/sockdir/*/xrdp_display_* 2>/dev/null || true)
  else
    mapfile -t displays < <(sudo sh -c 'ls -1t /run/xrdp/sockdir/*/xrdp_display_* 2>/dev/null || true')
  fi

  for candidate in "${displays[@]}"; do
    [[ -n $candidate ]] || continue
    owner=$(stat -c %U "$candidate" 2>/dev/null || sudo stat -c %U "$candidate" 2>/dev/null || true)
    [[ $owner == sshtest ]] || continue
    display=":${candidate##*_}"
    break
  done
fi

[[ -n $display ]] || exit 0

if [[ $(id -un) == sshtest ]]; then
  DISPLAY="$display" XAUTHORITY=/home/sshtest/.Xauthority xdpyinfo 2>/dev/null |
    awk '/dimensions:/{print $2}' || true
else
  sudo -u sshtest env DISPLAY="$display" XAUTHORITY=/home/sshtest/.Xauthority xdpyinfo 2>/dev/null |
    awk '/dimensions:/{print $2}' || true
fi
