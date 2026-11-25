#!/usr/bin/env bash
# tests/sshd/down.sh - stop only the sshd instances up.sh started.
# Never runs pkill sshd: the user's own daemons must survive (TOOLING.md).
#
# up.sh records the listening sshd pid and the xrdp/xrdp-sesman pids. A
# listening daemon forks one session process per connection, which in turn owns
# the user's shell: all of them are descendants of that pid, so the tree is
# stopped deepest-first and no process outside the fixture is touched.
set -euo pipefail
cd "$(dirname "$0")"
OUT="$PWD/out"

kill_tree() {
  local parent=$1 child
  for child in $(sudo pgrep -P "$parent" 2>/dev/null || true); do
    kill_tree "$child"
  done
  sudo kill "$parent" 2>/dev/null || true
}

for pidfile in "$OUT"/*.pid; do
  [[ -e $pidfile ]] || continue
  pid="$(cat "$pidfile" 2>/dev/null || true)"
  name="$(basename "$pidfile" .pid)"
  if [[ -n $pid ]] && sudo kill -0 "$pid" 2>/dev/null; then
    kill_tree "$pid"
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
