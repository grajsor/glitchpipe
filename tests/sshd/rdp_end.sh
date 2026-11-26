#!/usr/bin/env bash
# tests/sshd/rdp_end.sh - end sshtest's xrdp desktop the way a log-off does.
#
# The fixture's .xsession is "exec xterm", so the xterm is sshtest's whole
# desktop: killing it ends the X session, and the RDP client sees the server
# end the session (a normal end, not a network failure).
set -euo pipefail

sudo pkill -u sshtest -x xterm || true
echo ended
