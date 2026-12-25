#!/bin/sh
# focus.sh - the focus job's steps, run by the runner on the CI container as
# user "runner" (installed to /usr/local/lib/shh-ci/focus.sh by install.sh).
# A focused run: only the tests a filter names, on the build VM, never the
# full gate and never a release (TOOLING.md "Focused runs on the build VM").
#
#   focus.sh resolve   check the inputs; ref, filter, catalogue, id
#   focus.sh start     fail fast if the VM is away; wait while it is busy; start shh-focus
#   focus.sh stage P   print the log until phase P of build.ps1 ends; fail if it fails
#   focus.sh wait      print the log until "<id> focus done"; the whole run has at most WAIT_MINUTES
#   focus.sh collect   copy the zip back and print the results; fail unless green
#
# The VM side is ci/vm-focus.ps1 (<home>\focus.ps1, task shh-focus),
# the same one ci\focus.ps1 starts from the development machine.
set -eu
. "$(dirname "$0")/infra.sh"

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
STATUS="$REPO_DIR\\artifacts\\focus.status"
LOG="$REPO_DIR\\artifacts\\focus\\focus.log"
SUMMARY="$REPO_DIR\\artifacts\\focus\\focus-summary.txt"
HEARTBEAT="$VM_HOME\\focus-heartbeat.txt"
TASK=shh-focus
KIND=focus
SERVER=https://scm.safehex.se
REPO=bmr/shh
WAIT_MINUTES=70   # a filter that selects every acceptance test is the longest focused run; plus up to 20 minutes waiting for the fixture lock
BUSY_MINUTES=20   # longest wait for a gate, probe or focus run already on the VM

out() { echo "$1=$2" >> "${GITHUB_OUTPUT:-/dev/stdout}"; }
die() { echo "::error::$*"; echo "error: $*" >&2; exit 1; }

# Run a PowerShell script (stdin) on the VM; see gate.sh for why it is encoded.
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
        grep -v -e 'CLIXML' -e '<Objs' -e 'post-quantum' -e 'store now' -e 'server may need' "$err" >&2 || true
        rm -f "$err"
        return $rc
    fi
}
vm() { printf '%s\n' "$1" | vmps; }

# follow, follow_reset and stream_log: the run's log and phases as it runs.
. "$(dirname "$0")/follow.sh"

resolve() {
    [ "${GITHUB_EVENT_NAME:-workflow_dispatch}" = workflow_dispatch ] \
        || die "focus runs only by hand (workflow_dispatch)"
    ref=${INPUT_REF:-}
    filter=${INPUT_FILTER:-}
    catalogue=${INPUT_CATALOGUE:-false}
    windows_rdp=${INPUT_WINDOWS_RDP:-false}
    [ -n "$ref" ] || die "no ref"
    printf '%s' "$ref" | grep -Eq '^[A-Za-z0-9._/-]+$' || die "bad ref '$ref'"
    [ -n "$filter" ] || die "no filter: a focused run names its tests"
    # A dotnet test filter only: no quotes, $, backticks or ;, so it cannot
    # leave the JSON string it is written into on the VM.
    printf '%s' "$filter" | grep -Eq '^[A-Za-z0-9_.~=!&|(), -]+$' \
        || die "the filter may only hold letters, digits and _ . ~ = ! & | ( ) , - and spaces"
    case $catalogue in true|false) ;; *) die "catalogue must be true or false" ;; esac
    case $windows_rdp in true|false) ;; *) die "windows_rdp must be true or false" ;; esac

    refs=$(git ls-remote "$SERVER/$REPO.git") || die "the server did not answer"
    sha=$(printf '%s\n' "$refs" | awk -v ref="$ref" '$2 == "refs/heads/" ref || $2 == "refs/tags/" ref { print $1; exit }')
    [ -n "$sha" ] || printf '%s' "$ref" | grep -Eqx '[0-9a-f]{7,40}' || die "no branch or tag '$ref' on the server"
    id="f${GITHUB_RUN_ID:-local}-$(date +%s)"
    echo "machine=$MACHINE ref=$ref sha=${sha:-?} catalogue=$catalogue windows_rdp=$windows_rdp id=$id"
    echo "filter=$filter"
    out ref "$ref"; out filter "$filter"; out catalogue "$catalogue"; out windows_rdp "$windows_rdp"; out id "$id"
}

busy() {
    s=$(vm "@('shh-gate','shh-focus','shh-probe') | ForEach-Object { (Get-ScheduledTask -TaskName \$_ -ErrorAction SilentlyContinue).State }") \
        || return 2
    printf '%s' "$s" | tr -d '\r' | grep -qx Running
}

start() {
    : "${ID:?}" "${REF:?}" "${FILTER:?}" "${CATALOGUE:?}"
    # No heartbeat while this job only waits for the VM: an older job's
    # marker in the shared workspace goes first (vmps).
    rm -f "$FOLLOW_STATE/beat"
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
    if [ "${WINDOWS_RDP:-false}" = true ]; then rdp=true; else rdp=false; fi
    follow_reset
    touch "$FOLLOW_STATE/beat"
    vmps >/dev/null <<EOF
@{ id = '$ID'; ref = '$REF'; filter = '$FILTER'; catalogue = \$$cat; windowsRdp = \$$rdp; heartbeat = \$true } | ConvertTo-Json | Set-Content '$VM_HOME\\focus-request.json'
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

# The run's status lines; like every VM call, it writes the heartbeat too
# (vmps; ci/vm-focus.ps1 watches it).
status() {
    s=$(vm "Get-Content '$STATUS' -ErrorAction SilentlyContinue") || return 1
    printf '%s\n' "$s" | tr -d '\r'
}

wait_done() { : "${ID:?}"; follow; }

stage() { : "${ID:?}"; [ -n "${1:-}" ] || die "stage needs a phase name"; follow "$1"; }

collect() {
    : "${ID:?}"
    mkdir -p out
    scp -q "$VM:$VM_HOME_FWD/repos/shh/artifacts/focus-$ID.zip" "out/focus-$ID.zip" 2>/dev/null \
        || echo "no result zip from the VM"
    # The ref's ci/run-summary.ps1 output (folded sections), where it has one;
    # otherwise the result lines, each failure and the phase table from the log.
    vmps <<EOF | tr -d '\r' || true
[Console]::OutputEncoding = [Text.Encoding]::UTF8
if (Test-Path '$SUMMARY') { Get-Content '$SUMMARY' -Encoding utf8; return }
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
    # The verdict first: a failed build is named as such, not as "no test".
    case $verdict in
        *" green") ;;
        *) die "the focused run is not green: ${verdict:-no verdict}" ;;
    esac
    # A filter that ran no test is not a green run (vetting K-4): vm-focus.ps1
    # checks the TRX too; this checks it again for a VM copy that does not.
    # Each TRX is trx\<label>\<label>.trx, and the XPath count is 0 for a TRX
    # with no results (@($null).Count would be 1).
    executed=$(vmps <<'EOF' | tr -d '\r' | tail -n1
$dir = Join-Path $env:USERPROFILE 'repos\shh\artifacts\focus\trx'
$n = 0
foreach ($f in @(Get-ChildItem $dir -Filter *.trx -Recurse -ErrorAction SilentlyContinue)) { [xml]$x = Get-Content $f.FullName -Raw; $n += $x.SelectNodes('//*[local-name()="UnitTestResult"]').Count }
$n
EOF
)
    case $executed in ''|*[!0-9]*) die "the focused run's TRX files could not be counted: ${executed:-no answer}" ;; esac
    [ "$executed" -gt 0 ] || die "the focused run executed no test"
}

case ${1:-} in
    resolve) resolve ;;
    start) start ;;
    stage) shift; stage "$*" ;;
    wait) wait_done ;;
    collect) collect ;;
    *) die "usage: focus.sh resolve|start|stage <phase>|wait|collect" ;;
esac
