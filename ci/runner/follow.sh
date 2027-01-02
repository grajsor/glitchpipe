# follow.sh - sourced by gate.sh and focus.sh: start a run on the build VM and
# follow it from the job's steps, printing its log as it grows (installed
# beside them).
#
# Before sourcing this file the caller sets KIND (gate or focus). After it, it
# sets LOG (the run's log on the VM), WAIT_MINUTES and BUSY_MINUTES, and what
# its job adds: SUMMARY for focus, PUBLIC_REPO and NIGHTLY_FILE for gate. The
# run's ID and the job's other inputs are in the environment when its
# functions run.
#
# build.ps1 writes "<id> phase start|done <s>|failed <s> <name>" lines to the
# status file (TOOLING.md "CI"), so a step can wait for one phase: the
# workflow shows each phase as a step of its own, with its time.

# The build machine: the run's machine input (MACHINE, set for the whole job
# by the workflow). laptop (the default, also for the nightly and tag pushes)
# is build-vm, the BUILD_VM_* values; vm is the old build VM, old-vm, the
# OLD_BUILD_VM_* values (install.sh writes both ssh hosts).
# VM_HOME is that machine's home folder, where its repo, task scripts,
# requests and heartbeats live.
MACHINE=${MACHINE:-laptop}
case $MACHINE in
    laptop)
        VM=build-vm
        VM_HOME='C:\Users\test'
        [ -z "${BUILD_VM_HOME:-}" ] || VM_HOME=$BUILD_VM_HOME ;;
    vm)
        [ -n "${OLD_BUILD_VM_HOST:-}" ] || { echo "::error::machine vm: no OLD_BUILD_VM_HOST in infra.env"; exit 1; }
        VM=old-vm
        VM_HOME='C:\Users\test'
        [ -z "${OLD_BUILD_VM_HOME:-}" ] || VM_HOME=$OLD_BUILD_VM_HOME ;;
    *) echo "::error::machine must be laptop or vm, not '$MACHINE'"; exit 1 ;;
esac
VM_HOME_FWD=$(printf '%s' "$VM_HOME" | tr '\\' '/')
REPO_DIR="$VM_HOME\\repos\\shh"
STATUS="$REPO_DIR\\artifacts\\$KIND.status"
HEARTBEAT="$VM_HOME\\$KIND-heartbeat.txt"
REQUEST="$VM_HOME\\$KIND-request.json"
TASK=shh-$KIND
SERVER=https://scm.safehex.se
REPO=bmr/glitchpipe

out() { echo "$1=$2" >> "${GITHUB_OUTPUT:-/dev/stdout}"; }
die() { echo "::error::$*"; echo "error: $*" >&2; exit 1; }

# Run a PowerShell script (stdin) on the VM. Write scripts with printf or a
# heredoc, never echo: dash's echo turns the \t in C:\Users\test (a VM_HOME) into a tab.
# PowerShell's progress records and ssh's key-exchange notice go to stderr;
# they are shown only when the command fails, with the loaded names scrubbed.
#
# Once this job has started its run (start leaves $FOLLOW_STATE/beat), every
# call also writes the heartbeat the VM task watches: with no word from the
# runner for 30 seconds (the job was cancelled, or the runner died), the task
# stops its run itself (vetting K-10). Not before: a wait for the VM to be free
# must not keep a cancelled run's watchdog quiet.
vmps() {
    enc=$({ if [ -n "${ID:-}" ] && [ -f "$FOLLOW_STATE/beat" ]; then
            printf "Set-Content -Path '%s' -Value (Get-Date -Format o)\n" "$HEARTBEAT"
        fi; cat; } | iconv -f UTF-8 -t UTF-16LE | base64 -w0)
    err=$(mktemp)
    if ssh "$VM" "powershell -NoProfile -NonInteractive -EncodedCommand $enc" 2>"$err"; then
        rm -f "$err"
    else
        rc=$?
        grep -v -e 'CLIXML' -e '<Objs' -e 'post-quantum' -e 'store now' -e 'server may need' "$err" | scrub >&2 || true
        rm -f "$err"
        return $rc
    fi
}
vm() { printf '%s\n' "$1" | vmps; }

# The run's status lines; fails when the VM can't be asked, so wait can tell a
# lost VM from a quiet one. Like every VM call, it writes the heartbeat too
# (vmps; ci/vm-run.ps1 watches it).
status() {
    s=$(vm "Get-Content '$STATUS' -ErrorAction SilentlyContinue") || return 1
    printf '%s\n' "$s" | tr -d '\r'
}

wait_done() { : "${ID:?}"; follow; }

stage() { : "${ID:?}"; [ -n "${1:-}" ] || die "stage needs a phase name"; follow "$1"; }

FOLLOW_STATE=out/.follow
# Between two looks at the VM. A look is one login and one PowerShell there,
# beside the window tests, and writes the heartbeat (vmps): the VM stops a run
# after 30 s without one.
POLL_SECONDS=4

# PowerShell for the VM's scheduled tasks: State <name> is 4 while the task runs
# and 0 when there is none. Get-ScheduledTask says the same, but loading its
# module takes the laptop 4 s of every login (2026-12-26).
TASKS='$service = New-Object -ComObject Schedule.Service; $service.Connect(); $folder = $service.GetFolder("\")
function State($name) { try { [int]$folder.GetTask($name).State } catch { 0 } }'

# Called at the start: a job's steps share the workspace, never an older job's state.
follow_reset() { rm -rf "$FOLLOW_STATE"; mkdir -p "$FOLLOW_STATE"; }

# start_run <request>: write the request (a PowerShell hashtable), start TASK
# and print the run's first lines, in one login. While the VM is busy with any
# of its three tasks (a run started there by hand; Forgejo queues its own) it
# waits, at most BUSY_MINUTES, so a stuck task ends the job instead of hanging
# it. The heartbeat begins with the run and not before: a wait for the VM to be
# free must not keep a cancelled run's watchdog quiet. The status file goes
# first: a login lost on its way back may have started this id once already.
start_run() {
    rm -f "$FOLLOW_STATE/beat"
    free_by=$(( $(date +%s) + BUSY_MINUTES * 60 ))
    waiting=
    lost=0
    while :; do
        if got=$(vmps <<EOF
$TASKS
if (-not (State '$TASK')) { 'missing'; return }
if (4 -in (State 'shh-gate'), (State 'shh-focus'), (State 'shh-probe')) { 'busy'; return }
Set-Content -Path '$HEARTBEAT' -Value (Get-Date -Format o)
$1 | ConvertTo-Json | Set-Content '$REQUEST'
Remove-Item '$STATUS' -ErrorAction SilentlyContinue
[void]\$folder.GetTask('$TASK').Run(\$null)
'sent'
for (\$i = 0; \$i -lt 80; \$i++) {
    \$mine = @(Get-Content '$STATUS' -ErrorAction SilentlyContinue | Where-Object { \$_.StartsWith('$ID ') })
    if (\$mine.Count) { \$mine; return }
    Start-Sleep -Milliseconds 250
}
EOF
        ); then
            lost=0
            got=$(printf '%s\n' "$got" | tr -d '\r')
            answer=$(printf '%s\n' "$got" | head -n1)
        else
            [ -n "$waiting" ] || die "the build VM ($VM) is unreachable"
            lost=$((lost + 1))
            [ $lost -lt 4 ] || die "lost the build VM while waiting for it to be free"
            answer=busy
        fi
        case $answer in
            sent) break ;;
            busy) ;;
            missing) die "the build VM has no $TASK task" ;;
            *) die "the build VM did not say whether $TASK started" ;;
        esac
        [ -n "$waiting" ] || echo "the build VM is busy (a gate, probe or focus run); waiting up to $BUSY_MINUTES minutes"
        waiting=yes
        [ "$(date +%s)" -lt "$free_by" ] || die "the build VM stayed busy for $BUSY_MINUTES minutes"
        sleep 15
    done
    follow_reset
    touch "$FOLLOW_STATE/beat"
    i=0
    while ! printf '%s\n' "$got" | grep "^$ID "; do
        [ $i -lt 12 ] || die "$TASK did not start the run within 60 s"
        i=$((i + 1))
        sleep 2
        got=$(status) || got=
    done
}

# The whole run's deadline, fixed by the first step that follows it.
follow_deadline() {
    mkdir -p "$FOLLOW_STATE"
    f="$FOLLOW_STATE/deadline"
    [ -s "$f" ] || echo $(( $(date +%s) + WAIT_MINUTES * 60 )) > "$f"
    cat "$f"
}

# look: one login for the task's state, the run's status lines and the log's
# lines not printed yet. Read in this order: a task that has ended has written
# its verdict, and with the verdict the log is whole. Sets state, mine and
# shown, and leaves the log's length and its new lines in $FOLLOW_STATE/new.
# Fails when the VM can't be asked, so a lost VM is told from a quiet one.
look() {
    mkdir -p "$FOLLOW_STATE"
    shown=$(cat "$FOLLOW_STATE/shown" 2>/dev/null || echo 0)
    vmps > "$FOLLOW_STATE/raw" 2>/dev/null <<EOF || return 1
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$TASKS
"state \$(State '$TASK')"
Get-Content '$STATUS' -ErrorAction SilentlyContinue | Where-Object { \$_.StartsWith('$ID ') }
\$l = @(Get-Content '$LOG' -ErrorAction SilentlyContinue)
"log \$(\$l.Count)"
\$l | Select-Object -Skip $shown
EOF
    tr -d '\r' < "$FOLLOW_STATE/raw" > "$FOLLOW_STATE/got"
    state=$(sed -n '1s/^state //p' "$FOLLOW_STATE/got")
    # Up to the first "log" line; the log itself may hold lines like these.
    mine=$(sed '/^log [0-9][0-9]*$/,$d' "$FOLLOW_STATE/got" | grep "^$ID " || true)
    sed -n '/^log [0-9][0-9]*$/,$p' "$FOLLOW_STATE/got" | sed '1s/^log //' > "$FOLLOW_STATE/new"
    [ -s "$FOLLOW_STATE/new" ]
}

# The log as plain text: the runner takes a line that begins with :: or ##[ for
# a command to itself (an error, a word to hide, commands off).
plain() { LC_ALL=C sed -e 's/^::/ ::/' -e 's/^##\[/ ##[/'; }

# Print what the last look brought. The log's last line may be half written, so
# it waits for the next look, unless $1 is "all" (the run has ended).
print_log() {
    total=$(head -n1 "$FOLLOW_STATE/new")
    if [ "$total" -lt "$shown" ]; then
        echo 0 > "$FOLLOW_STATE/shown"   # a new log: start it again
        return 0
    fi
    [ "$total" -gt "$shown" ] || return 0
    if [ "${1:-}" = all ]; then
        tail -n +2 "$FOLLOW_STATE/new" | plain
        echo "$total" > "$FOLLOW_STATE/shown"
    else
        tail -n +2 "$FOLLOW_STATE/new" | sed '$d' | plain
        echo $((total - 1)) > "$FOLLOW_STATE/shown"
    fi
}

# The seconds of "<id> phase <word> <s> <name>", or nothing.
phase_seconds() {
    printf '%s\n' "$2" | awk -v id="$ID" -v word="$1" -v name="$3" '
        $1 == id && $2 == "phase" && $3 == word {
            rest = $0; sub(/^[^ ]+ [^ ]+ [^ ]+ [^ ]+ /, "", rest)
            if (rest == name) { print $4; exit }
        }'
}

# follow [phase]: print the log until the phase ends, or with no phase until
# the run ends. Fails when the phase fails, once the run has ended and its
# results are there, or when the run ends red before it.
follow() {
    want=${1:-}
    end=$(follow_deadline)
    heard=$(date +%s)
    stopped=0
    while [ "$(date +%s)" -lt "$end" ]; do
        if look; then
            heard=$(date +%s)
            if verdict=$(printf '%s\n' "$mine" | grep "^$ID $KIND done" | tail -n1) && [ -n "$verdict" ]; then
                print_log all
                [ -n "$want" ] || return 0
                if seconds=$(phase_seconds done "$mine" "$want") && [ -n "$seconds" ]; then
                    echo "$want: done in $seconds s"; return 0
                fi
                if seconds=$(phase_seconds failed "$mine" "$want") && [ -n "$seconds" ]; then
                    die "$want failed after $seconds s"
                fi
                if ! printf '%s\n' "$mine" | grep -q "^$ID phase "; then
                    echo "this ref's build.ps1 reports no phases: the log above is the whole run"
                fi
                case $verdict in
                    *" green") echo "$want did not run"; return 0 ;;
                    *) die "the run ended before $want: ${verdict#"$ID "}" ;;
                esac
            fi
            print_log
            if [ -n "$want" ]; then
                if seconds=$(phase_seconds done "$mine" "$want") && [ -n "$seconds" ]; then
                    echo "$want: done in $seconds s"; return 0
                fi
                # A failed phase is reported with the verdict (above): until then the
                # VM still writes the results that the Results step fetches.
            fi
            # Three looks in a row, some 12 s: the task may be about to write its verdict.
            if [ "${state:-4}" != 4 ]; then
                stopped=$((stopped + 1))
                if [ $stopped -ge 3 ]; then
                    print_log all
                    die "$TASK stopped without a verdict for $ID"
                fi
            else
                stopped=0
            fi
        elif [ $(( $(date +%s) - heard )) -ge 300 ]; then
            die "lost the build VM for 5 minutes"
        fi
        sleep "$POLL_SECONDS"
    done
    if look; then print_log all; fi
    # No more heartbeats: within 30 s the VM's watchdog ends the run's own
    # processes, gives the fixture lock back and stops the task. Stopping the
    # task from here would end the watchdog too and leave all that behind, so
    # that is only for a watchdog that is gone.
    rm -f "$FOLLOW_STATE/beat"
    i=0
    while [ $i -lt 30 ]; do
        sleep "$POLL_SECONDS"
        if look && [ "${state:-4}" != 4 ]; then
            die "no verdict after $WAIT_MINUTES minutes; the run was stopped"
        fi
        i=$((i + 1))
    done
    vmps >/dev/null 2>&1 <<EOF || true
Stop-ScheduledTask -TaskName $TASK
EOF
    die "no verdict after $WAIT_MINUTES minutes; $TASK was stopped"
}
