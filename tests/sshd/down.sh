#!/usr/bin/env bash
# tests/sshd/down.sh - stop only the sshd instances up.sh started.
# Never runs pkill sshd: the user's own daemons must survive (TOOLING.md).
set -euo pipefail
cd "$(dirname "$0")"
OUT="$PWD/out"

for pidfile in "$OUT"/*.pid; do
  [[ -e $pidfile ]] || continue
  pid="$(cat "$pidfile" 2>/dev/null || true)"
  name="$(basename "$pidfile" .pid)"
  if [[ -n $pid ]] && sudo kill -0 "$pid" 2>/dev/null; then
    sudo kill "$pid" 2>/dev/null || true
    for _ in $(seq 1 20); do
      sudo kill -0 "$pid" 2>/dev/null || break
      sleep 0.1
    done
    sudo kill -9 "$pid" 2>/dev/null || true
    printf 'down.sh: stopped %s (pid %s)\n' "$name" "$pid"
  else
    printf 'down.sh: %s was not running\n' "$name"
  fi
  rm -f "$pidfile"
done
