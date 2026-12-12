#!/usr/bin/env bash
# tests/sshd/ssh_kill.sh <client-port> - kill the sshd session whose peer port is <client-port>.
#
# The fixture is one machine for every run: another test process, another
# machine's gate, even a person's shell can be connected as sshtest at the same
# time. The old "every sshtest session" kill took those with it (vetting K-1),
# so the kill names the test's own connection by its client port: the second
# field of `$SSH_CLIENT` inside one of its shells, or the "port N" in the
# fixture log's newest "Accepted publickey ..." line.
#
# That connection's sshd session processes die: on OpenSSH >= 9.8 the
# root-owned [priv] monitor and the user's child (both sshd-session) share its
# socket, and ss lists both; every one of them is killed. The listener, and
# every other connection of the user, stay.
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "ssh_kill.sh: one client port is needed (the connection's own)" >&2
  exit 2
fi

port=$1
if [[ ! $port =~ ^[0-9]+$ ]] || ((port < 1 || port > 65535)); then
  echo "ssh_kill.sh: not a port: $port" >&2
  exit 2
fi

# A port something listens on here is a server port (2222 would be every
# session on modern), never a client's.
if [[ -n $(sudo ss -ltnH "sport = :$port" 2>/dev/null) ]]; then
  echo "ssh_kill.sh: $port is a server port here, not a client port" >&2
  exit 2
fi

# The established connections whose peer (the client) port is <port>, and the
# sshd processes that own them. With a state filter ss prints no state column:
# the fields are recv-q, send-q, local, peer, process. Only the peer column is
# matched; the process column must name an sshd (a local client's own `ssh`
# has the same connection from the other end).
pids=$(sudo ss -tnpH state established 2>/dev/null |
  awk -v peer=":$port" '
    $4 ~ (peer "$") {
      proc = ""
      for (i = 5; i <= NF; i++) {
        proc = proc " " $i
      }
      if (proc ~ /sshd/) {
        print proc
      }
    }' |
  grep -o 'pid=[0-9][0-9]*' | cut -d= -f2 | sort -u || true)

killed=0
for pid in $pids; do
  # Never another program that happens to have this peer port: only the
  # fixture's own sshd session processes answer.
  comm=$(ps -o comm= -p "$pid" 2>/dev/null || true)
  case $comm in
    sshd|sshd-session)
      if sudo kill "$pid" 2>/dev/null; then
        killed=$((killed + 1))
      fi
      ;;
  esac
done

if [[ $killed -eq 0 ]]; then
  echo "ssh_kill.sh: no sshd session with client port $port" >&2
  exit 1
fi

echo "killed $killed sshd session(s) for client port $port"
