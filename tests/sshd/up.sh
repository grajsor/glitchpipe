#!/usr/bin/env bash
# tests/sshd/up.sh - idempotent SSH test fixture for LiveTests.
#
# Run from Windows with:  wsl.exe -e bash tests/sshd/up.sh
#
# Starts four foreground sshd daemons (as root) on ports 2222-2225 and a
# Kerberos KDC (as you) on 8888, and writes
# their pids to tests/sshd/out/.  Everything generated (keys, password, logs)
# lives in out/ and is gitignored.  Re-running replaces nothing that already
# works: packages, user, keys and daemons are all checked first.
set -euo pipefail
cd "$(dirname "$0")"
OUT="$PWD/out"
mkdir -p "$OUT"
# 711, not 700: sshd drops to sshtest before it reads KRB5_CONFIG while
# storing a delegated ticket. The files inside stay private.
chmod 711 "$OUT"
PASS_FILE="$OUT/password"
PASSPHRASE="fixture-passphrase"
SSHD=/usr/sbin/sshd

say() { printf 'up.sh: %s\n' "$*"; }
die() { printf 'up.sh: error: %s\n' "$*" >&2; exit 1; }
# A closed localhost port can hang instead of refusing under WSL's mirrored
# networking (the build laptop): every probe gives up after a second.
listening() { timeout 1 bash -c "exec 3<>/dev/tcp/127.0.0.1/$1" 2>/dev/null; }

# Private material in out/ is 600, including files left 644 by an older
# chmod -R. The two directories sshd must traverse are 711; krb5.conf is the
# one file sshtest reads, so it is 644. This is a no-op on the WSL user.
fix_out_modes() {
  [[ $(id -u) -eq 0 ]] || return 0
  sudo chmod -R go-rwx "$OUT"
  sudo chmod 711 "$OUT" "$KRB"
  sudo chmod 644 "$KRB/krb5.conf"
}

# --- 1. packages -----------------------------------------------------------
missing=()
for p in openssh-server vim htop tmux python3 krb5-kdc krb5-admin-server krb5-user python3-gssapi xauth x11-utils xrdp xorgxrdp xterm libpam-google-authenticator; do
  dpkg -s "$p" >/dev/null 2>&1 || missing+=("$p")
done
if ((${#missing[@]})); then
  say "installing ${missing[*]}"
  sudo DEBIAN_FRONTEND=noninteractive apt-get update -qq
  sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -qq "${missing[@]}"
fi
[[ -x $SSHD ]] || die "$SSHD not found after install"

# A packaged sshd this run installed goes off: it starts on 22 (ssh.socket),
# Windows' own port under mirrored networking, and the fixture runs its own.
# One already there stays: a container's own sshd is how the build machine
# reaches it.
if [[ " ${missing[*]} " == *" openssh-server "* ]]; then
  sudo systemctl disable --now ssh.socket ssh.service 2>/dev/null || true
fi
# Nor the packaged KDC: the fixture runs its own realm (section 4).
sudo systemctl disable --now krb5-kdc.service krb5-admin-server.service 2>/dev/null || true
# xrdp has its own packaged services; the fixture runs the daemons itself.
sudo systemctl disable --now xrdp.service xrdp-sesman.service 2>/dev/null || true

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

# The second hidden-prompt user (Task 3): password, then a TOTP code.
if ! id sshtest2fa >/dev/null 2>&1; then
  say "creating user sshtest2fa"
  sudo useradd -m -s /bin/bash sshtest2fa
fi
printf 'sshtest2fa:%s\n' "$PASS" | sudo chpasswd
TOTP_SECRET_FILE="$PWD/totp_secret"
[[ -s $TOTP_SECRET_FILE ]] || die "totp_secret is missing"
# 17: a code from four minutes before or after counts, so a clock that is off
# by a little (WSL after a sleep) fails no test.
TOTP_SECRET="$(tr -d '[:space:]' <"$TOTP_SECRET_FILE")"
GA_FILE=/home/sshtest2fa/.google_authenticator
{
  printf '%s\n' "$TOTP_SECRET"
  printf '%s\n' '" TOTP_AUTH'
  printf '%s\n' '" WINDOW_SIZE 17'
} >"$OUT/google_authenticator"
sudo install -o sshtest2fa -g sshtest2fa -m 400 "$OUT/google_authenticator" "$GA_FILE"
rm -f "$OUT/google_authenticator"

# The user Install Public Key… tests give keys to (PLAN.md 2.3): its ~/.ssh is
# theirs to make and remove, so no other user's keys are touched.
if ! id sshtestkeys >/dev/null 2>&1; then
  say "creating user sshtestkeys"
  sudo useradd -m -s /bin/bash sshtestkeys
fi
printf 'sshtestkeys:%s\n' "$PASS" | sudo chpasswd

# The user who logs in with the password and then keyboard-interactive (F033).
if ! id sshtest2step >/dev/null 2>&1; then
  say "creating user sshtest2step"
  sudo useradd -m -s /bin/bash sshtest2step
fi
printf 'sshtest2step:%s\n' "$PASS" | sudo chpasswd

# The user whose SFTP never answers (vetting E-7): the subsystem request runs a
# program that writes text as an SFTP start-up would and then stops.
if ! id sshtestnosftp >/dev/null 2>&1; then
  say "creating user sshtestnosftp"
  sudo useradd -m -s /bin/bash sshtestnosftp
fi
printf 'sshtestnosftp:%s\n' "$PASS" | sudo chpasswd
NOT_SFTP=$(mktemp)
cat >"$NOT_SFTP" <<'SCRIPT'
#!/bin/sh
# An SFTP server that never answers: its first bytes are text, as when a
# chatty shell start-up file runs before sftp-server (fkshh vetting E-7).
echo "this is not sftp"
exec sleep 600
SCRIPT
sudo install -m 755 "$NOT_SFTP" /usr/local/bin/shh-not-sftp
rm -f "$NOT_SFTP"

PAM_MARK='# fkshh sshtest2fa'
if ! sudo grep -qF "$PAM_MARK" /etc/pam.d/sshd; then
  say "adding the PAM rule for sshtest2fa"
  grep -q '^@include[[:space:]]\+common-auth' /etc/pam.d/sshd ||
    die "/etc/pam.d/sshd has no common-auth include"
  tmp=$(mktemp)
  awk -v mark="$PAM_MARK" '
    { print }
    /^@include[[:space:]]+common-auth[[:space:]]*$/ && !added {
      print mark
      print "auth [success=1 default=ignore] pam_succeed_if.so quiet user notin sshtest2fa"
      print "auth required pam_google_authenticator.so"
      added = 1
    }' /etc/pam.d/sshd >"$tmp"
  sudo install -m 644 "$tmp" /etc/pam.d/sshd
  rm -f "$tmp"
fi
sudo grep -qF 'user notin sshtest2fa' /etc/pam.d/sshd ||
  die "the PAM rule for sshtest2fa is missing"

# The test users get no failure delay: pam_unix's ~2 s, which sshd rounds up,
# made every refused password in the tests cost 3.3-3.5 s (the 2026-12-14
# slow-test findings, C). Root and every other user keep it. On success the
# include below runs pam_unix again and the 2fa rule still applies.
NODELAY_MARK='# fkshh test users nodelay'
if ! sudo grep -qF "$NODELAY_MARK" /etc/pam.d/sshd; then
  say "adding the no-delay PAM rule for the test users"
  tmp=$(mktemp)
  awk -v mark="$NODELAY_MARK" '
    /^@include[[:space:]]+common-auth[[:space:]]*$/ && !added {
      print mark
      print "auth [success=1 default=ignore] pam_succeed_if.so quiet user notin sshtest:sshtest2fa:sshtestnosftp"
      print "auth [success=ok default=die] pam_unix.so nodelay"
      added = 1
    }
    { print }' /etc/pam.d/sshd >"$tmp"
  sudo install -m 644 "$tmp" /etc/pam.d/sshd
  rm -f "$tmp"
fi
sudo grep -qF "$NODELAY_MARK" /etc/pam.d/sshd ||
  die "the no-delay PAM rule for the test users is missing"

say "sshtest keyboard-interactive is unchanged (the PAM rule excludes it)"

# What a killed test run left: each test removes its own folder at its end.
# Only a day-old one goes, so a run in progress keeps its files.
sudo find /tmp /dev/shm -maxdepth 1 -name 'shh-files-*' -mmin +1440 -exec rm -rf {} +

# The fixture's shell must be UTF-8: vim, printf's \u escapes and the
# wide-character terminal test all depend on it. The containers have no
# LANG by default; WSL supplied one.
for rc in .bashrc .profile; do
  if ! sudo grep -q '^export LANG=C.UTF-8' "/home/sshtest/$rc" 2>/dev/null; then
    printf '%s\n' 'export LANG=C.UTF-8' | sudo tee -a "/home/sshtest/$rc" >/dev/null
  fi
done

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

# A user CA and keys it certifies. None of these keys is in authorized_keys:
# they log in on modern only through their certificate.
genkey "$OUT/user_ca" ed25519 "" ""
genkey "$OUT/client_cert_ed25519" ed25519 "" ""
genkey "$OUT/client_cert_rsa" rsa 3072 ""
genkey "$OUT/client_cert_other" ed25519 "" ""
certify() { # certify <key> <principal>
  [[ -s $1-cert.pub ]] && return 0
  say "certifying $(basename "$1") for $2"
  # ssh-keygen refuses a CA key others can read, and files under /mnt/c always
  # look that way: sign with a private copy in WSL's own /tmp.
  local ca
  ca="$(mktemp)"
  cp "$OUT/user_ca" "$ca"
  chmod 600 "$ca"
  ssh-keygen -q -s "$ca" -I fkshh-fixture -n "$2" "$1.pub"
  rm -f "$ca"
}
certify "$OUT/client_cert_ed25519" sshtest
certify "$OUT/client_cert_rsa" sshtest
certify "$OUT/client_cert_other" somebody-else

# Authorize the four fixture public keys for sshtest.
sudo install -d -o sshtest -g sshtest -m 700 /home/sshtest/.ssh
cat "$OUT"/client_ed25519.pub \
    "$OUT"/client_ecdsa384.pub \
    "$OUT"/client_rsa3072.pub \
    "$OUT"/client_ed25519_enc.pub | sudo tee /home/sshtest/.ssh/authorized_keys >/dev/null
sudo chown sshtest:sshtest /home/sshtest/.ssh/authorized_keys
sudo chmod 600 /home/sshtest/.ssh/authorized_keys

# The key-then-code user gets the same fixture client keys (F033).
sudo install -d -o sshtest2fa -g sshtest2fa -m 700 /home/sshtest2fa/.ssh
cat "$OUT"/client_ed25519.pub \
    "$OUT"/client_ecdsa384.pub \
    "$OUT"/client_rsa3072.pub \
    "$OUT"/client_ed25519_enc.pub | sudo tee /home/sshtest2fa/.ssh/authorized_keys >/dev/null
sudo chown sshtest2fa:sshtest2fa /home/sshtest2fa/.ssh/authorized_keys
sudo chmod 600 /home/sshtest2fa/.ssh/authorized_keys

# The user whose files a command of its own serves (PLAN.md 7.1): it logs in with
# the fixture's key only, and the SFTP server, without arguments, is all that its
# sudo starts without a password.
if ! id sshtestroot >/dev/null 2>&1; then
  say "creating user sshtestroot"
  sudo useradd -m -s /bin/bash sshtestroot
  sudo usermod -p '*' sshtestroot # no password fits; the ! of a new user can also refuse its key
fi
sudo install -d -o sshtestroot -g sshtestroot -m 700 /home/sshtestroot/.ssh
sudo install -o sshtestroot -g sshtestroot -m 600 "$OUT/client_ed25519.pub" /home/sshtestroot/.ssh/authorized_keys
SUDOERS=$(mktemp)
printf '%s\n' 'sshtestroot ALL=(root) NOPASSWD: /usr/lib/openssh/sftp-server ""' >"$SUDOERS"
sudo visudo -cf "$SUDOERS" >/dev/null || die "visudo rejected the rule for sshtestroot"
sudo install -m 440 "$SUDOERS" /etc/sudoers.d/shh-sshtestroot
rm -f "$SUDOERS"

# The daemons read PAM per login; this proves every config still parses. After
# the keys: a new checkout has no host keys before section 3 makes them.
# sshd -t needs its privilege-separation directory too: with the packaged
# service off (section 1, or a container), no unit makes it.
sudo install -d -m 755 /run/sshd
for conf in modern.conf kbd.conf legacy.conf kerberos.conf; do
  sudo "$SSHD" -t -f "$conf" || die "sshd -t rejected $conf"
done

# --- 4. Kerberos -----------------------------------------------------------
# A private MIT realm, SSHTEST.TEST, with its KDC on 127.0.0.1:8888. Config,
# database, sshd's keytab and ticket caches all live in out/krb5: KRB5_CONFIG
# points there, so the distro's /etc/krb5.conf is neither read nor changed.
REALM=SSHTEST.TEST
KRB="$OUT/krb5"
mkdir -p "$KRB"
chmod 711 "$KRB"
cat >"$KRB/krb5.conf" <<EOF
[libdefaults]
  default_realm = $REALM
  forwardable = true
  dns_lookup_kdc = false
  dns_lookup_realm = false
  dns_canonicalize_hostname = false
  rdns = false
[realms]
  $REALM = {
    kdc = 127.0.0.1:8888
  }
EOF
# sshd's unprivileged credential-store step reads this as sshtest.
chmod 644 "$KRB/krb5.conf"
cat >"$KRB/kdc.conf" <<EOF
[kdcdefaults]
  kdc_listen = 127.0.0.1:8888
  kdc_tcp_listen = 127.0.0.1:8888
[realms]
  $REALM = {
    database_name = $KRB/principal
    key_stash_file = $KRB/stash
    acl_file = $KRB/kadm5.acl
    max_life = 7d
  }
[logging]
  kdc = FILE:$KRB/kdc.log
EOF
export KRB5_CONFIG="$KRB/krb5.conf" KRB5_KDC_PROFILE="$KRB/kdc.conf"
if [[ ! -s $KRB/sshd.keytab ]]; then
  say "creating realm $REALM"
  rm -f "$KRB"/principal* "$KRB/stash"
  /usr/sbin/kdb5_util create -s -r "$REALM" -P "$(python3 -c 'import secrets; print(secrets.token_hex(16))')" >/dev/null
  /usr/sbin/kadmin.local -q "addprinc -randkey host/localhost" >/dev/null
  /usr/sbin/kadmin.local -q "addprinc -randkey host/127.0.0.1" >/dev/null
  /usr/sbin/kadmin.local -q "ktadd -k $KRB/sshd.keytab host/localhost host/127.0.0.1" >/dev/null
fi

# A client reaching the fixture by a host address or name asks for
# host/<name>. Run this on every up: an existing principal is left alone, and
# the keytab gains only the entries it lacks (a sabotaged keytab is repaired).
add_host_principal() {
  local name=$1 principal
  [[ -n $name && $name != 127.0.0.1 ]] || return 0
  principal="host/$name"
  if ! /usr/sbin/kadmin.local -q "listprincs" | grep -Fxq "$principal@$REALM"; then
    say "adding Kerberos principal $principal"
    /usr/sbin/kadmin.local -q "addprinc -randkey $principal" >/dev/null
  fi
  if ! klist -k "$KRB/sshd.keytab" 2>/dev/null | awk '{print $2}' | grep -Fxq "$principal@$REALM"; then
    say "adding $principal to sshd.keytab"
    /usr/sbin/kadmin.local -q "ktadd -k $KRB/sshd.keytab $principal" >/dev/null
  fi
}

for address in $(hostname -I); do
  add_host_principal "$address"
done
add_host_principal "$(hostname)"
add_host_principal "$(hostname -f 2>/dev/null || hostname)"

# sshtest's Kerberos password is the fixture password, set on every run.
/usr/sbin/kadmin.local -q "addprinc -pw $PASS sshtest" >/dev/null 2>&1 ||
  /usr/sbin/kadmin.local -q "cpw -pw $PASS sshtest" >/dev/null

# The pid of a daemon that already runs: its listening socket, else its
# process. A copied out/ can hold a stale pid (or another checkout's); what is
# running is what matters, not what the pid file says.
running_pid() { # running_pid <comm> [port]
  local comm=$1 port=${2:-} pid
  if [[ -n $port ]] && listening "$port"; then
    pid="$(sudo ss -ltnpH "sport = :$port" 2>/dev/null |
      sed -n 's/.*pid=\([0-9][0-9]*\).*/\1/p' | head -n 1)"
    [[ -n $pid ]] && { printf '%s\n' "$pid"; return 0; }
  fi
  pid="$(sudo pgrep -x "$comm" 2>/dev/null | head -n 1)"
  [[ -n $pid ]] && { printf '%s\n' "$pid"; return 0; }
  return 1
}

# One environment value of a pid: the KDC on 8888 carries the checkout's
# KRB5_CONFIG, so another checkout's KDC is told apart instead of adopted.
pid_env() { # pid_env <pid> <NAME>
  sudo cat "/proc/$1/environ" 2>/dev/null | tr '\0' '\n' | sed -n "s/^$2=//p" | head -n 1
}

kill_tree() { # kill_tree <pid>: the pid and every descendant, deepest first (as down.sh)
  local child
  for child in $(sudo pgrep -P "$1" 2>/dev/null || true); do
    kill_tree "$child"
  done
  sudo kill "$1" 2>/dev/null || true
}

# The out/ folder a fixture daemon was started from: its config (sshd), its
# KRB5_CONFIG (the KDC) or its log (xrdp's stdout). Nothing for any other
# process, so a daemon that is not a fixture's is never stopped here.
fixture_out_of() { # fixture_out_of <pid>
  local re='(/[^ ]*/tests/sshd/out)/' where
  for where in "$(sudo cat "/proc/$1/cmdline" 2>/dev/null | tr '\0' ' ')" \
    "$(pid_env "$1" KRB5_CONFIG)" "$(sudo readlink "/proc/$1/fd/1" 2>/dev/null)"; do
    [[ $where =~ $re ]] && { printf '%s\n' "${BASH_REMATCH[1]}"; return 0; }
  done
  return 1
}

# Another checkout's fixture daemon (a finished or deleted worktree's run left
# it up, holding files in that worktree): stop it so this checkout's starts.
# Fails, and stops nothing, for a daemon that is not a fixture's or is this one's.
take_over() { # take_over <pid> <what>
  local other
  other=$(fixture_out_of "$1") || return 1
  [[ $other != "$OUT" ]] || return 1
  say "stopping $2 (pid $1), left running by $other"
  stop_daemon "$1"
}

stop_daemon() { # stop_daemon <pid>: a fixture's, with its children, and wait until it is gone
  local _
  kill_tree "$1"
  for _ in $(seq 1 50); do
    sudo kill -0 "$1" 2>/dev/null || return 0
    sleep 0.1
  done
  sudo kill -9 "$1" 2>/dev/null || true
}

kdc_pid=""
if kdc_pid=$(running_pid krb5kdc 8888); then
  kdc_conf=$(pid_env "$kdc_pid" KRB5_CONFIG)
  if [[ ${kdc_conf:-} != "$KRB/krb5.conf" ]]; then
    take_over "$kdc_pid" "the KDC on 8888" ||
      die "a KDC on 8888 is not a fixture's (${kdc_conf:-unknown config}); stop it first"
    kdc_pid=""
  fi
fi
if [[ -n $kdc_pid ]]; then
  echo "$kdc_pid" >"$OUT/kdc.pid"
  say "kdc already running (pid $kdc_pid) on 8888"
else
  /usr/sbin/krb5kdc -n >/dev/null 2>&1 &
  echo $! >"$OUT/kdc.pid"
  for i in $(seq 1 50); do
    kill -0 "$(cat "$OUT/kdc.pid")" 2>/dev/null || die "kdc died while starting; see out/krb5/kdc.log"
    listening 8888 && break
    sleep 0.1
  done
  listening 8888 || die "kdc did not listen on 8888; see out/krb5/kdc.log"
  say "kdc up on 8888 (pid $(cat "$OUT/kdc.pid"))"
fi

fix_out_modes

# --- 5. daemons ------------------------------------------------------------
start_instance() { # start_instance <name> <port> <config> [VAR=value ...]
  local name=$1 port=$2 conf=$3 pidfile="$OUT/$1.pid"
  shift 3
  # The committed configs keep relative out/ paths; sudo resets the working
  # directory, so make an absolute-path copy under out/ and run that.
  local runconf="$OUT/$name.conf" wanted
  wanted="$(sed -e "s|^HostKey out/|HostKey $OUT/|" -e "s|^TrustedUserCAKeys out/|TrustedUserCAKeys $OUT/|" "$conf")"
  # The port, not the pid file: a stale pid reused by another process used to
  # say "already running" with nothing listening, and a missing pid file with
  # the daemon still listening used to delete the log it was writing (vetting
  # K-18). The port probe alone decides: adopting a same-named daemon that
  # listens elsewhere would leave this port dead. The listener is adopted only
  # when it runs this checkout's config ($OUT/<name>.conf, which sshd keeps
  # in its command line, also in its "[listener]" title): another checkout's
  # sshd would log to that checkout's out/, and this one's log would stay
  # empty (vetting V12-15; the KDC below is told apart the same way). One
  # started before the config was changed is this checkout's to start again.
  if listening "$port"; then
    local running cmdline
    running="$(sudo ss -ltnpH "sport = :$port" 2>/dev/null |
      sed -n 's/.*pid=\([0-9][0-9]*\).*/\1/p' | head -n 1)"
    [[ -n $running ]] || die "something listens on $port, but ss names no process for it"
    cmdline="$(sudo cat "/proc/$running/cmdline" 2>/dev/null | tr '\0' ' ' || true)"
    if [[ $cmdline == *"$runconf"* ]]; then
      if [[ $(cat "$runconf" 2>/dev/null) == "$wanted" ]]; then
        echo "$running" >"$pidfile"
        say "$name already running (pid $running) on $port"
        return 0
      fi
      say "$name.conf changed: starting $name again (pid $running)"
      stop_daemon "$running"
    else
      take_over "$running" "the $name listener on $port" ||
        die "the listener on $port (pid $running: ${cmdline:-no command line}) is not a fixture's $name sshd; stop it first"
    fi
  fi
  rm -f "$pidfile" "$OUT/$name.log"
  printf '%s\n' "$wanted" >"$runconf"
  # Validate first: a rejected algorithm must fail loudly, not silently.
  sudo env "$@" "$SSHD" -t -f "$runconf"
  sudo env "$@" "$SSHD" -D -e -f "$runconf" >"$OUT/$name.log" 2>&1 &
  local wrapper=$!
  local pid
  local i
  for i in $(seq 1 100); do
    if listening "$port"; then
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
start_instance kerberos 2225 "$PWD/kerberos.conf" \
  KRB5_CONFIG="$KRB/krb5.conf" KRB5_KTNAME="FILE:$KRB/sshd.keytab"

# --- 6. xrdp (RDP) ---------------------------------------------------------
# xrdp listens on 3390 with its own generated TLS certificate; xorgxrdp draws
# the session and an xterm is sshtest's whole desktop, because the tests only
# need a display whose size they can read back.
XRDP_VERSION="$(xrdp --version 2>/dev/null | head -n 1 | awk '{print $2}')"
printf '%s\n' "$XRDP_VERSION" >"$OUT/xrdp.version"
if printf '0.10\n%s\n' "$XRDP_VERSION" | sort -V -C 2>/dev/null; then
  say "xrdp $XRDP_VERSION (in-place resize)"
else
  say "xrdp ${XRDP_VERSION:-unknown} (< 0.10: resizes by reconnecting)"
fi

# The port is set once; a re-run leaves a changed xrdp.ini alone.
if ! grep -qx 'port=3390' /etc/xrdp/xrdp.ini 2>/dev/null; then
  sudo sed -i 's/^port=3389$/port=3390/' /etc/xrdp/xrdp.ini
fi
grep -qx 'port=3390' /etc/xrdp/xrdp.ini || die "could not set xrdp's port to 3390"

# WSLg mounts /tmp/.X11-unix read-only, and xorgxrdp cannot create its sockets
# there. Unmounting it means WSLg GUI apps need `wsl --shutdown` afterwards.
# WSLg can put the mount back between runs, and an unmount can race that: what
# matters is that the directory is writable.
if mountpoint -q /tmp/.X11-unix; then
  say "unmounting WSLg's read-only /tmp/.X11-unix (run 'wsl --shutdown' later for WSLg GUI apps)"
  sudo umount /tmp/.X11-unix 2>/dev/null || true
  if mountpoint -q /tmp/.X11-unix; then
    sudo touch /tmp/.X11-unix/.fkshh-writable 2>/dev/null ||
      die "/tmp/.X11-unix is still read-only; run 'wsl --shutdown' and up.sh again"
    sudo rm -f /tmp/.X11-unix/.fkshh-writable
  else
    sudo install -d -m 1777 /tmp/.X11-unix
  fi
fi

sudo install -o sshtest -g sshtest -m 755 "$PWD/xsession" /home/sshtest/.xsession

start_xrdp_process() { # start_xrdp_process <name> <wait-port|""> <command...>
  local name=$1 port=$2 pidfile="$OUT/$1.pid"
  shift 2
  local running
  if [[ -n $port ]] && ! listening "$port"; then
    # xrdp serves each connection in a child of the same name, which can outlive
    # the listener: such a leftover is no server to adopt.
    for running in $(sudo pgrep -x "$name" 2>/dev/null || true); do
      if fixture_out_of "$running" >/dev/null; then
        say "stopping $name (pid $running), which no longer listens on $port"
        stop_daemon "$running"
      fi
    done
  elif running=$(running_pid "$name" "$port") && ! take_over "$running" "$name"; then
    echo "$running" >"$pidfile"
    if [[ -n $port ]]; then
      say "$name already running (pid $running) on $port"
    else
      say "$name already running (pid $running)"
    fi
    return 0
  fi
  rm -f "$pidfile" "$OUT/$name.log"
  sudo "$@" --nodaemon >"$OUT/$name.log" 2>&1 &
  local wrapper=$!
  local i pid
  if [[ -z $port ]]; then
    sleep 0.5
    if ! sudo kill -0 "$wrapper" 2>/dev/null; then
      cat "$OUT/$name.log" >&2 || true
      die "$name died while starting; see out/$name.log"
    fi
    echo "$wrapper" >"$pidfile"
    say "$name up (pid $wrapper)"
    return 0
  fi
  for i in $(seq 1 100); do
    if listening "$port"; then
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

start_xrdp_process xrdp-sesman "" xrdp-sesman
start_xrdp_process xrdp 3390 xrdp

# New daemon logs are 600 too; the directories stay traversable.
fix_out_modes

say "fixture is up: localhost:2222 (modern), :2223 (kbd), :2224 (legacy), :2225 (kerberos), :3390 (xrdp)"
say "password: $PASS_FILE   passphrase: $PASSPHRASE"
# The tests use SSH_TEST_HOST for this. Print every address the host has: a
# container is reached by its address, not by WSL's localhost forwarding.
say "fixture addresses: $(hostname -I | xargs)"
