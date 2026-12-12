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
# Only that connection's sshd session child dies (on OpenSSH >= 9.8 its name is
# sshd-session); its root-owned [priv] parent exits with it. The listener, and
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

# The established connection whose peer (the client) port is <port>, with the
# sshd processes that own it. With a state filter ss prints no state column:
# the fields are recv-q, send-q, local, peer, process. Both ends' lines exist
# (the server's and the client's own `ssh`), so the process must be an sshd.
pids=$(sudo ss -tnpH state established 2>/dev/null |
  awk -v peer=":$port" '
    {
      proc = ""
      seen = 0
      for (i = 1; i <= NF; i++) {
        if ($i ~ (peer "$")) {
          seen = 1
        }
        else if ($i ~ /^users:\(/ && $i ~ /sshd/) {
          proc = $i
        }
      }
      if (seen && proc != "") {
        print proc
      }
    }' |
  sed -n 's/.*pid=\([0-9][0-9]*\).*/\1/p' | sort -u)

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
