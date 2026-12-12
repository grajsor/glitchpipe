# follow.sh - sourced by gate.sh and focus.sh: follow a run on the build VM
# from the job's steps, printing its log as it grows (installed beside them).
#
# The caller defines vmps, die and status (all its run's status lines), and
# sets ID (the run id), TASK (the VM's scheduled task), KIND (gate or focus),
# LOG (the run's log on the VM) and WAIT_MINUTES.
#
# build.ps1 writes "<id> phase start|done <s>|failed <s> <name>" lines to the
# status file (TOOLING.md "CI"), so a step can wait for one phase: the
# workflow shows each phase as a step of its own, with its time.

FOLLOW_STATE=out/.follow
POLL_SECONDS=10   # every poll writes the heartbeat (vmps): the VM stops a run after 120 s without one

# Called by start: a job's steps share the workspace, never an older job's state.
follow_reset() { rm -rf "$FOLLOW_STATE"; mkdir -p "$FOLLOW_STATE"; }

# The whole run's deadline, fixed by the first step that follows it.
follow_deadline() {
    mkdir -p "$FOLLOW_STATE"
    f="$FOLLOW_STATE/deadline"
    [ -s "$f" ] || echo $(( $(date +%s) + WAIT_MINUTES * 60 )) > "$f"
    cat "$f"
}

# Print the log's lines not printed yet. The last line may be half written, so
# it waits for the next call, unless $1 is "all" (the run has ended).
stream_log() {
    mkdir -p "$FOLLOW_STATE"
    shown=$(cat "$FOLLOW_STATE/shown" 2>/dev/null || echo 0)
    got=$(vmps <<EOF
[Console]::OutputEncoding = [Text.Encoding]::UTF8
\$l = @(Get-Content '$LOG' -ErrorAction SilentlyContinue)
\$l.Count
\$l | Select-Object -Skip $shown
EOF
) || return 0
    got=$(printf '%s\n' "$got" | tr -d '\r')
    total=$(printf '%s\n' "$got" | head -n1)
    case $total in ''|*[!0-9]*) return 0 ;; esac
    if [ "$total" -lt "$shown" ]; then
        echo 0 > "$FOLLOW_STATE/shown"   # a new log: start it again
        return 0
    fi
    [ "$total" -gt "$shown" ] || return 0
    if [ "${1:-}" = all ]; then
        printf '%s\n' "$got" | tail -n +2
        echo "$total" > "$FOLLOW_STATE/shown"
    else
        printf '%s\n' "$got" | tail -n +2 | sed '$d'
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
# the run ends. Fails when the phase fails, or when the run ends red before it.
follow() {
    want=${1:-}
    end=$(follow_deadline)
    quiet=0
    while [ "$(date +%s)" -lt "$end" ]; do
        if s=$(status 2>/dev/null); then
            quiet=0
            mine=$(printf '%s\n' "$s" | grep "^$ID " || true)
            if verdict=$(printf '%s\n' "$mine" | grep "^$ID $KIND done" | tail -n1) && [ -n "$verdict" ]; then
                stream_log all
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
            stream_log
            if [ -n "$want" ]; then
                if seconds=$(phase_seconds done "$mine" "$want") && [ -n "$seconds" ]; then
                    echo "$want: done in $seconds s"; return 0
                fi
                if seconds=$(phase_seconds failed "$mine" "$want") && [ -n "$seconds" ]; then
                    die "$want failed after $seconds s"
                fi
            fi
            if state=$(vmps <<EOF 2>/dev/null
(Get-ScheduledTask -TaskName $TASK).State
EOF
) && [ "$(printf '%s' "$state" | tr -d '\r\n')" != Running ]; then
                sleep 10
                status 2>/dev/null | grep -q "^$ID $KIND done" && continue
                stream_log all
                die "$TASK stopped without a verdict for $ID"
            fi
        else
            quiet=$((quiet + 1))
            [ $quiet -ge 20 ] && die "lost the build VM for 5 minutes"
        fi
        sleep $POLL_SECONDS
    done
    stream_log all
    vmps >/dev/null 2>&1 <<EOF || true
Stop-ScheduledTask -TaskName $TASK
EOF
    die "no verdict after $WAIT_MINUTES minutes; $TASK was stopped"
}
