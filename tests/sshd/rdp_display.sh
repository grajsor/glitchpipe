#!/usr/bin/env bash
# tests/sshd/rdp_display.sh - set display to the sshtest xrdp X display an RDP
# client is attached to, else sshtest's newest one. Sourced by rdp_size.sh and
# rdp_x.sh: sets `display` and prints nothing. The caller has `set -euo
# pipefail` already on.

display=""

# The display xrdp is attached to: the newest such, if more than one.
mapfile -t connected < <(awk '$6 == "03" && $8 ~ /\/xrdp_display_[0-9]+$/ { print $8 }' /proc/net/unix 2>/dev/null | sort -u)
if ((${#connected[@]})); then
  newest=""
  for path in "${connected[@]}"; do
    n=${path##*_}
    socket=/tmp/.X11-unix/X$n
    if [[ -e $socket ]]; then
      [[ $(stat -c '%U' "$socket" 2>/dev/null || true) == sshtest ]] || continue
    fi
    if [[ -z $newest || $path -nt $newest ]] 2>/dev/null; then
      newest=$path
      display=":$n"
    fi
  done
fi

# Otherwise the newest display: a filesystem X11 socket.
while [[ -z $display ]] && IFS= read -r candidate; do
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
