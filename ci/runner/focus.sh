#!/bin/sh
# focus.sh - the focus job's steps, run by the runner on the CI container as
# user "runner" (installed to /usr/local/lib/shh-ci/focus.sh by install.sh).
# A focused run: only the tests a filter names, on the build VM, never the
# full gate and never a release (TOOLING.md "Focused runs on the build VM").
#
#   focus.sh resolve   check the inputs; ref, filter, catalogue, id
#   focus.sh start     fail fast if the VM is away; wait while it is busy; start shh-focus
#   focus.sh wait      until "<id> focus done", at most WAIT_MINUTES
#   focus.sh collect   copy the zip back and print the results; fail unless green
#
# The VM side is ci/vm-focus.ps1 (C:\Users\test\focus.ps1, task shh-focus),
# the same one ci\focus.ps1 starts from the development machine.
set -eu

VM=build-vm
REPO_DIR='C:\Users\test\repos\shh'
STATUS="$REPO_DIR\\artifacts\\focus.status"
LOG="$REPO_DIR\\artifacts\\focus\\focus.log"
SERVER=https://scm.safehex.se
REPO=bmr/shh
WAIT_MINUTES=50   # the non-Regression acceptance set is the longest focused run
BUSY_MINUTES=20   # longest wait for a gate, probe or focus run already on the VM

out() { echo "$1=$2" >> "${GITHUB_OUTPUT:-/dev/stdout}"; }
die() { echo "::error::$*"; echo "error: $*" >&2; exit 1; }

# Run a PowerShell script (stdin) on the VM; see gate.sh for why it is encoded.
vmps() {
    enc=$(iconv -f UTF-8 -t UTF-16LE | base64 -w0)
    err=$(mktemp)
    if ssh "$VM" "powershell -NoProfile -NonInteractive -EncodedCommand $enc" 2>"$err"; then
        rm -f "$err"
    else
        rc=$?
        grep -v -e 'CLIXML' -e '<Objs' -e 'post-quantum' -e 'store now' -e 'server may need' "$err" >&2 || true
        rm -f "$err"
        return $rc
    fi
}
vm() { printf '%s\n' "$1" | vmps; }

resolve() {
    [ "${GITHUB_EVENT_NAME:-workflow_dispatch}" = workflow_dispatch ] \
        || die "focus runs only by hand (workflow_dispatch)"
    ref=${INPUT_REF:-}
    filter=${INPUT_FILTER:-}
    catalogue=${INPUT_CATALOGUE:-false}
    [ -n "$ref" ] || die "no ref"
    printf '%s' "$ref" | grep -Eq '^[A-Za-z0-9._/-]+$' || die "bad ref '$ref'"
    [ -n "$filter" ] || die "no filter: a focused run names its tests"
    # A dotnet test filter only: no quotes, $, backticks or ;, so it cannot
    # leave the JSON string it is written into on the VM.
    printf '%s' "$filter" | grep -Eq '^[A-Za-z0-9_.~=!&|(), -]+$' \
        || die "the filter may only hold letters, digits and _ . ~ = ! & | ( ) , - and spaces"
    case $catalogue in true|false) ;; *) die "catalogue must be true or false" ;; esac

    sha=$(git ls-remote "$SERVER/$REPO.git" "refs/heads/$ref" "refs/tags/$ref" | head -n1 | cut -f1)
    id="f${GITHUB_RUN_ID:-local}-$(date +%s)"
    echo "ref=$ref sha=${sha:-?} catalogue=$catalogue id=$id"
    echo "filter=$filter"
    out ref "$ref"; out filter "$filter"; out catalogue "$catalogue"; out id "$id"
}

busy() {
    s=$(vm "@('shh-gate','shh-focus','shh-probe') | ForEach-Object { (Get-ScheduledTask -TaskName \$_ -ErrorAction SilentlyContinue).State }") \
        || return 2
    printf '%s' "$s" | tr -d '\r' | grep -qx Running
}

start() {
    : "${ID:?}" "${REF:?}" "${FILTER:?}" "${CATALOGUE:?}"
    vm '(Get-ScheduledTask -TaskName shh-focus).State' >/dev/null 2>&1 \
        || die "the build VM ($VM) is unreachable or has no shh-focus task"

    if busy; then
        echo "the build VM is busy (a gate, probe or focus run); waiting up to $BUSY_MINUTES minutes"
        deadline=$(( $(date +%s) + BUSY_MINUTES * 60 ))
        while busy; do
            [ "$(date +%s)" -lt "$deadline" ] || die "the build VM stayed busy for $BUSY_MINUTES minutes"
            sleep 30
        done
        echo "the build VM is free"
    fi

    [ "$CATALOGUE" = true ] && cat=true || cat=false
    vmps >/dev/null <<EOF
@{ id = '$ID'; ref = '$REF'; filter = '$FILTER'; catalogue = \$$cat } | ConvertTo-Json | Set-Content C:\\Users\\test\\focus-request.json
Start-ScheduledTask -TaskName shh-focus
EOF
    i=0
    while [ $i -lt 12 ]; do
        sleep 5
        if status | grep -q "^$ID focus started"; then status | grep "^$ID "; return 0; fi
        i=$((i + 1))
    done
    die "shh-focus did not start the run within 60 s"
}

status() {
    s=$(vm "Get-Content '$STATUS' -ErrorAction SilentlyContinue") || return 1
    printf '%s\n' "$s" | tr -d '\r'
}

wait_done() {
    : "${ID:?}"
    deadline=$(( $(date +%s) + WAIT_MINUTES * 60 ))
    seen=
    quiet=0
    while [ "$(date +%s)" -lt "$deadline" ]; do
        if s=$(status 2>/dev/null); then
            quiet=0
            new=$(printf '%s\n' "$s" | grep "^$ID " || true)
            [ "$new" != "$seen" ] && printf '%s\n' "$new" | grep -vxF -- "$seen" || true
            seen=$new
            if printf '%s\n' "$new" | grep -q "^$ID focus done"; then return 0; fi
            if state=$(vm '(Get-ScheduledTask -TaskName shh-focus).State' 2>/dev/null) &&
                [ "$(printf '%s' "$state" | tr -d '\r\n')" != Running ]; then
                sleep 10
                status | grep -q "^$ID focus done" && return 0
                die "shh-focus stopped without a verdict for $ID"
            fi
        else
            quiet=$((quiet + 1))
            [ $quiet -ge 10 ] && die "lost the build VM for 5 minutes"
        fi
        sleep 30
    done
    vm 'Stop-ScheduledTask -TaskName shh-focus' >/dev/null 2>&1 || true
    die "no verdict after $WAIT_MINUTES minutes; shh-focus was stopped"
}

collect() {
    : "${ID:?}"
    mkdir -p out
    scp -q "$VM:C:/Users/test/repos/shh/artifacts/focus-$ID.zip" "out/focus-$ID.zip" 2>/dev/null \
        || echo "no result zip from the VM"
    # The result lines, each failure with its message, and the phase table.
    vmps <<EOF | tr -d '\r' || true
\$log = Get-Content '$LOG' -ErrorAction SilentlyContinue
if (-not \$log) { 'no focus.log on the VM'; return }
\$log | Select-String -Pattern '^\s*Failed ', '^\s*Error Message:', '^(Passed|Failed)!', '^\s+(Skipped|Passed|Failed)\s+\d' -Context 0,2 | ForEach-Object { \$_.ToString() }
''
\$at = (\$log | Select-String -Pattern 'phase' | Select-Object -Last 1).LineNumber
if (\$at) { \$log | Select-Object -Skip (\$at - 1) -First 40 } else { \$log | Select-Object -Last 40 }
EOF
    verdict=$(status | grep "^$ID focus done" | tail -n1)
    echo
    echo "$verdict"
    case $verdict in
        *" green") ;;
        *) die "the focused run is not green: ${verdict:-no verdict}" ;;
    esac
}

case ${1:-} in
    resolve) resolve ;;
    start) start ;;
    wait) wait_done ;;
    collect) collect ;;
    *) die "usage: focus.sh resolve|start|wait|collect" ;;
esac
