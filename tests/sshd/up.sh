#!/usr/bin/env bash
# tests/sshd/up.sh - idempotent SSH test fixture for LiveTests.
#
# Run from Windows with:  wsl.exe -e bash tests/sshd/up.sh
#
# Starts three foreground sshd daemons (as root) on ports 2222-2224 and writes
# their pids to tests/sshd/out/.  Everything generated (keys, password, logs)
# lives in out/ and is gitignored.  Re-running replaces nothing that already
# works: packages, user, keys and daemons are all checked first.
set -euo pipefail
cd "$(dirname "$0")"
OUT="$PWD/out"
mkdir -p "$OUT"
chmod 700 "$OUT"
PASS_FILE="$OUT/password"
PASSPHRASE="fixture-passphrase"
SSHD=/usr/sbin/sshd

say() { printf 'up.sh: %s\n' "$*"; }
die() { printf 'up.sh: error: %s\n' "$*" >&2; exit 1; }

# --- 1. packages -----------------------------------------------------------
missing=()
for p in openssh-server vim htop tmux python3; do
  dpkg -s "$p" >/dev/null 2>&1 || missing+=("$p")
done
if ((${#missing[@]})); then
  say "installing ${missing[*]}"
  sudo DEBIAN_FRONTEND=noninteractive apt-get update -qq
  sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -qq "${missing[@]}"
fi
[[ -x $SSHD ]] || die "$SSHD not found after install"

# The tests start their own daemons; port 22 is not used.
sudo systemctl disable --now ssh.socket 2>/dev/null || true
sudo systemctl disable --now ssh.service 2>/dev/null || true

# --- 2. test user ----------------------------------------------------------
if ! id sshtest >/dev/null 2>&1; then
  say "creating user sshtest"
  sudo useradd -m -s /bin/bash sshtest
fi
if [[ ! -s $PASS_FILE ]]; then
  umask 077
  python3 - <<'PY' >"$PASS_FILE"
import secrets, string
alphabet = string.ascii_letters + string.digits
print(''.join(secrets.choice(alphabet) for _ in range(24)))
PY
fi
PASS="$(cat "$PASS_FILE")"
printf 'sshtest:%s\n' "$PASS" | sudo chpasswd

# --- 3. keys ---------------------------------------------------------------
genkey() { # genkey <path> <type> <bits|"" > <passphrase>
  local path=$1 type=$2 bits=$3 pass=$4
  [[ -s $path ]] && return 0
  local args=(-q -t "$type" -N "$pass" -C "ssh-fixture" -f "$path")
  [[ -n $bits ]] && args+=(-b "$bits")
  say "generating $(basename "$path")"
  ssh-keygen "${args[@]}"
}
umask 077
genkey "$OUT/host_ed25519" ed25519 "" ""
genkey "$OUT/host_ecdsa256" ecdsa 256 ""
genkey "$OUT/host_rsa3072" rsa 3072 ""
genkey "$OUT/client_ed25519" ed25519 "" ""
genkey "$OUT/client_ecdsa384" ecdsa 384 ""
genkey "$OUT/client_rsa3072" rsa 3072 ""
genkey "$OUT/client_ed25519_enc" ed25519 "" "$PASSPHRASE"

# Authorize the four fixture public keys for sshtest.
sudo install -d -o sshtest -g sshtest -m 700 /home/sshtest/.ssh
cat "$OUT"/client_ed25519.pub \
    "$OUT"/client_ecdsa384.pub \
    "$OUT"/client_rsa3072.pub \
    "$OUT"/client_ed25519_enc.pub | sudo tee /home/sshtest/.ssh/authorized_keys >/dev/null
sudo chown sshtest:sshtest /home/sshtest/.ssh/authorized_keys
sudo chmod 600 /home/sshtest/.ssh/authorized_keys


# --- 4. daemons ------------------------------------------------------------
start_instance() { # start_instance <name> <port> <config>
  local name=$1 port=$2 conf=$3 pidfile="$OUT/$1.pid"
  if [[ -s $pidfile ]] && sudo kill -0 "$(cat "$pidfile")" 2>/dev/null; then
    say "$name already running (pid $(cat "$pidfile")) on $port"
    return 0
  fi
  rm -f "$pidfile" "$OUT/$name.log"
  # The committed configs keep relative HostKey paths; sudo resets the working
  # directory, so make an absolute-path copy under out/ and run that.
  local runconf="$OUT/$name.conf"
  sed "s|^HostKey out/|HostKey $OUT/|" "$conf" >"$runconf"
  # Validate first: a rejected algorithm must fail loudly, not silently.
  sudo "$SSHD" -t -f "$runconf"
  sudo "$SSHD" -D -e -f "$runconf" >"$OUT/$name.log" 2>&1 &
  local wrapper=$!
  local pid
  local i
  for i in $(seq 1 100); do
    if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then
      exec 3>&- 2>/dev/null || true
      exec 3<&- 2>/dev/null || true
      # $! is the sudo wrapper; sudo may fork, so record the real listener.
      pid="$(sudo ss -ltnpH "sport = :$port" 2>/dev/null |
        sed -n 's/.*pid=\([0-9][0-9]*\).*/\1/p' | head -n 1)"
      [[ -n $pid ]] || pid=$wrapper
      echo "$pid" >"$pidfile"
      say "$name up on $port (pid $pid)"
      return 0
    fi
    if ! sudo kill -0 "$wrapper" 2>/dev/null; then
      cat "$OUT/$name.log" >&2 || true
      die "$name died while starting; see out/$name.log"
    fi
    sleep 0.1
  done
  cat "$OUT/$name.log" >&2 || true
  die "$name did not listen on $port"
}

start_instance modern 2222 "$PWD/modern.conf"
start_instance kbd 2223 "$PWD/kbd.conf"
start_instance legacy 2224 "$PWD/legacy.conf"

# WSL's localhost forwarding is normally on.  If it is not, the tests can use
# SSH_TEST_HOST: print the address to use.
say "WSL address: $(hostname -I | awk '{print $1}')"
say "fixture is up: localhost:2222 (modern), :2223 (kbd), :2224 (legacy)"
say "password: $PASS_FILE   passphrase: $PASSPHRASE"
