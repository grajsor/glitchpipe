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
KIND=focus
. "$(dirname "$0")/follow.sh"

LOG="$REPO_DIR\\artifacts\\focus\\focus.log"
SUMMARY="$REPO_DIR\\artifacts\\focus\\focus-summary.txt"
WAIT_MINUTES=70   # a filter that selects every acceptance test is the longest focused run; plus up to 20 minutes waiting for the fixture lock
BUSY_MINUTES=20   # longest wait for a gate, probe or focus run already on the VM

resolve() {
    [ "${GITHUB_EVENT_NAME:-workflow_dispatch}" = workflow_dispatch ] \
        || die "focus runs only by hand (workflow_dispatch)"
    ref=${INPUT_REF:-}
    filter=${INPUT_FILTER:-}
    catalogue=${INPUT_CATALOGUE:-false}
    windows_rdp=${INPUT_WINDOWS_RDP:-false}
    [ -n "$ref" ] || die "no ref"
    # The whole value, line breaks included: grep would pass it for one good line.
    case $ref in *[!A-Za-z0-9._/-]*) die "bad ref '$ref'" ;; esac
    [ -n "$filter" ] || die "no filter: a focused run names its tests"
    # A dotnet test filter only: no quotes, $, backticks or ;, so it cannot
    # leave the JSON string it is written into on the VM.
    case $filter in
        *[!A-Za-z0-9_.~=\!\&\|\(\),\ -]*) die "the filter may only hold letters, digits and _ . ~ = ! & | ( ) , - and spaces" ;;
    esac
    # It goes to the VM on a command line, which Windows ends at 8191 characters.
    [ ${#filter} -le 2000 ] || die "the filter has ${#filter} characters, at most 2000 go: name the tests by a shorter part (Name~...) or make two runs"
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

start() {
    : "${ID:?}" "${REF:?}" "${FILTER:?}" "${CATALOGUE:?}"
    [ "$CATALOGUE" = true ] && cat=true || cat=false
    if [ "${WINDOWS_RDP:-false}" = true ]; then rdp=true; else rdp=false; fi
    start_run "@{ id = '$ID'; ref = '$REF'; filter = '$FILTER'; catalogue = \$$cat; windowsRdp = \$$rdp; heartbeat = \$true }"
}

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
