#!/bin/sh
# gate.sh - the CI job's steps, run by the runner on the CI container as user
# "runner" (installed to /usr/local/lib/shh-ci/gate.sh by install.sh).
#
#   gate.sh resolve   what to run: ref, version, mode, release, skip, id; a release's text is checked here
#   gate.sh start     fail fast if the VM is away or busy; write the request; start shh-gate
#   gate.sh stage P   print the log until phase P of build.ps1 ends; fail if it fails
#   gate.sh wait      print the log until "<id> gate done"; the whole run has at most 80 minutes (20 of them for the fixture lock)
#   gate.sh collect   copy the zip back and print the summary; fail unless green
#   gate.sh publish   copy the exe back and make the release (RELEASE_TOKEN)
#   gate.sh nightly-done   remember the commit a green nightly ran
#
# The VM side is ci/vm-bootstrap.ps1 (<home>\gate.ps1) and ci/vm-gate.ps1.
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
STATUS="$REPO_DIR\\artifacts\\gate.status"
LOG="$REPO_DIR\\artifacts\\gate.log"
HEARTBEAT="$VM_HOME\\gate-heartbeat.txt"
TASK=shh-gate
KIND=gate
SERVER=https://scm.safehex.se
REPO=bmr/shh
NIGHTLY_FILE="$HOME/last-green-nightly"
WAIT_MINUTES=80   # a nightly takes about 37 minutes on the VM (2026-12-09), a release gate about 9; plus up to 20 minutes waiting for the fixture lock
BUSY_MINUTES=20   # longest wait for a hand-started gate or probe to finish

out() { echo "$1=$2" >> "${GITHUB_OUTPUT:-/dev/stdout}"; }
die() { echo "::error::$*"; echo "error: $*" >&2; exit 1; }

# Run a PowerShell script (stdin) on the VM. Write scripts with printf or a
# heredoc, never echo: dash's echo turns the \t in C:\Users\test (a VM_HOME) into a tab.
# PowerShell's progress records and ssh's key-exchange notice go to stderr;
# they are shown only when the command fails.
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

# YYMMDD.N with a real date and N from 1 to 65535.
is_release_tag() {
    printf '%s' "$1" | grep -Eq '^[0-9]{6}\.[0-9]{1,5}$' || return 1
    d=${1%%.*}; n=${1#*.}
    [ "$n" -ge 1 ] && [ "$n" -le 65535 ] || return 1
    [ "$(date -d "20${d%????}-$(echo "$d" | cut -c3-4)-${d#????}" +%y%m%d 2>/dev/null)" = "$d" ]
}

# The id of $1 (refs/heads/... or refs/tags/...) on the server, or nothing: for
# a release tag the tag object's own, so that it stands for the text as well.
# Whole names only: ls-remote's own patterns match the end of a name.
server_id() {
    refs=$(git ls-remote "$SERVER/$REPO.git") || die "the server did not answer"
    printf '%s\n' "$refs" | awk -v ref="$1" '$2 == ref { print $1; exit }'
}

# Tells the signing Pi "<tag> <sha256>"; at most a minute, so that a Pi that
# hangs holds up no release.
tell_signer() { timeout 60 ssh signer "$1 $2" 2>&1; }

# The text of release $1, checked: its tag must sum up every change since the
# last release (release-notes.sh). Only the history is fetched, no files.
release_text() {
    lib=$(cd "$(dirname "$0")" && pwd)
    history=$(mktemp -d)
    rc=0
    { git init -q --bare "$history" \
        && git -C "$history" fetch -q --filter=tree:0 "$SERVER/$REPO.git" '+refs/tags/*:refs/tags/*' \
        && GIT_DIR=$history "$lib/release-notes.sh" page "$1"; } || rc=1
    rm -rf "$history"
    return $rc
}

resolve() {
    event=${GITHUB_EVENT_NAME:-workflow_dispatch}
    mode=full; release=false; skip=false
    case $event in
        # The nightly is the full gate plus the dormant real-Windows RDP
        # tests (build.ps1 -WindowsRdp), which run nowhere else. It runs every
        # test; a release (a tag) runs the Release tests only (vm-gate.ps1).
        schedule) ref=master; mode=nightly ;;
        # A pushed YYMMDD.N tag is a release: gate it and, if green, publish it
        # in the same run (the by-hand publish stays for a retry).
        push) ref=${GITHUB_REF_NAME:?}; release=true ;;
        workflow_dispatch)
            ref=${INPUT_REF:-master}
            mode=${INPUT_MODE:-full}
            [ "${INPUT_PUBLISH:-false}" = true ] && release=true ;;
        *) die "unexpected trigger '$event'" ;;
    esac
    case $mode in full|build-only|nightly) ;; *) die "mode must be full, build-only or nightly, not '$mode'" ;; esac
    printf '%s' "$ref" | grep -Eq '^[A-Za-z0-9._/-]+$' || die "bad ref '$ref'"

    version=
    if is_release_tag "$ref"; then version=$ref; fi
    if [ "$event" = push ] && [ -z "$version" ]; then die "tag '$ref' is not YYMMDD.N with a real date"; fi
    if [ "$release" = true ]; then
        [ -n "$version" ] || die "publish needs a YYMMDD.N tag as the ref, not '$ref'"
        # By hand, build-only plus publish is an untested release: the build
        # is stamped and published without the tests, and the release says so.
        if [ "$mode" = build-only ]; then echo "publish with mode $mode: an untested release (no tests run)"; fi
        # No text, no release: said now, not after the tests. A release that
        # is out already is only tested again (publish).
        code=$(curl -s -o /dev/null -w '%{http_code}' "$SERVER/api/v1/repos/$REPO/releases/tags/$version")
        case $code in
            200) echo "release $version is already out: its text is not checked" ;;
            404) release_text "$version" || die "release $version has no complete text (above; TOOLING.md \"To publish a release\")" ;;
            *) die "cannot tell whether release $version exists (HTTP $code)" ;;
        esac
    fi

    # A version is a tag, whatever branch has the same name.
    sha=
    [ -n "$version" ] || sha=$(server_id "refs/heads/$ref")
    [ -n "$sha" ] || sha=$(server_id "refs/tags/$ref")
    [ -n "$sha" ] || { [ -z "$version" ] && printf '%s' "$ref" | grep -Eqx '[0-9a-f]{7,40}'; } \
        || die "no branch or tag '$ref' on the server"
    if [ "$event" = schedule ] && [ -n "$sha" ] && [ -f "$NIGHTLY_FILE" ] && [ "$(cat "$NIGHTLY_FILE")" = "$sha" ]; then
        skip=true
        echo "master is still $sha, which the last green nightly gated: nothing to do."
    fi

    id="${GITHUB_RUN_ID:-local}-$(date +%s)"
    echo "machine=$MACHINE ref=$ref version=${version:-none} mode=$mode release=$release skip=$skip id=$id sha=${sha:-?}"
    out ref "$ref"; out version "$version"; out mode "$mode"; out release "$release"
    out skip "$skip"; out id "$id"; out sha "$sha"
}

# The VM is busy with any of its three tasks: a gate started by hand while a
# focus run tests must wait for it, as focus.sh waits for a gate (vetting K-5).
busy() {
    s=$(vm "@('shh-gate','shh-focus','shh-probe') | ForEach-Object { (Get-ScheduledTask -TaskName \$_ -ErrorAction SilentlyContinue).State }") \
        || return 2
    printf '%s' "$s" | tr -d '\r' | grep -qx Running
}

start() {
    : "${ID:?}" "${REF:?}" "${MODE:?}"
    # No heartbeat while this job only waits for the VM: an older job's
    # marker in the shared workspace goes first (vmps).
    rm -f "$FOLLOW_STATE/beat"
    # No pipe here: its status would be tr's, and an unreachable VM would pass.
    state=$(vm '(Get-ScheduledTask -TaskName shh-gate).State' 2>/dev/null) \
        || die "the build VM ($VM) is unreachable"
    state=$(printf '%s' "$state" | tr -d '\r\n')
    [ -n "$state" ] || die "the build VM has no shh-gate task"

    # A gate, probe or focus run started by hand on the VM (outside Forgejo,
    # which queues its own runs) is waited for, not failed on: at most
    # BUSY_MINUTES, so a stuck task ends the job instead of hanging it.
    busy_rc=0
    busy || busy_rc=$?
    if [ "$busy_rc" = 0 ]; then
        echo "the build VM is busy (a gate, probe or focus run); waiting up to $BUSY_MINUTES minutes"
        deadline=$(( $(date +%s) + BUSY_MINUTES * 60 ))
        lost=0
        while :; do
            [ "$(date +%s)" -lt "$deadline" ] || die "the build VM stayed busy for $BUSY_MINUTES minutes"
            sleep 30
            busy_rc=0
            busy || busy_rc=$?
            if [ "$busy_rc" = 2 ]; then
                lost=$((lost + 1))
                [ $lost -ge 4 ] && die "lost the build VM while waiting for it to be free"
            else
                lost=0
                [ "$busy_rc" = 0 ] || break
            fi
        done
        echo "the build VM is free"
    elif [ "$busy_rc" = 2 ]; then
        die "lost the build VM while asking whether it is busy"
    fi

    follow_reset
    touch "$FOLLOW_STATE/beat"
    vmps >/dev/null <<EOF
@{ id = '$ID'; ref = '$REF'; sha = '${SHA:-}'; version = '${VERSION:-}'; mode = '$MODE'; heartbeat = \$true } | ConvertTo-Json | Set-Content '$VM_HOME\\gate-request.json'
Start-ScheduledTask -TaskName shh-gate
EOF
    i=0
    while [ $i -lt 12 ]; do
        sleep 5
        if status | grep -q "^$ID gate started"; then status; return 0; fi
        i=$((i + 1))
    done
    die "shh-gate did not start the run within 60 s"
}

# Fails when the VM can't be asked, so wait can tell a lost VM from a quiet one.
# Like every VM call, it writes the heartbeat too (vmps; ci/vm-bootstrap.ps1
# watches it).
status() {
    s=$(vm "Get-Content '$STATUS' -ErrorAction SilentlyContinue") || return 1
    printf '%s\n' "$s" | tr -d '\r'
}

wait_done() { : "${ID:?}"; follow; }

stage() { : "${ID:?}"; [ -n "${1:-}" ] || die "stage needs a phase name"; follow "$1"; }

collect() {
    : "${ID:?}"
    mkdir -p out
    scp -q "$VM:$VM_HOME_FWD/repos/shh/artifacts/gate-$ID.zip" "out/gate-$ID.zip" 2>/dev/null \
        || echo "no result zip from the VM"
    # Folded sections (::group::): results, failures, phases, slowest tests,
    # time per class (ci/run-summary.ps1).
    vmps <<EOF | tr -d '\r' || true
[Console]::OutputEncoding = [Text.Encoding]::UTF8
Get-Content '$REPO_DIR\\artifacts\\gate-summary.txt' -Encoding utf8 -ErrorAction SilentlyContinue
EOF
    verdict=$(status | grep "^$ID gate done" | tail -n1)
    echo
    echo "$verdict"
    case $verdict in
        *" green") ;;
        *) die "the gate is not green: ${verdict:-no verdict}" ;;
    esac
}

publish() {
    : "${ID:?}" "${SHA:?}" "${VERSION:?}" "${RELEASE_TOKEN:?RELEASE_TOKEN is not set}"
    status | grep -qx "$ID at $SHA" \
        || die "the build VM does not say that it built $SHA (its gate.ps1 is an older copy? TOOLING.md \"Changing it\")"
    exe="out/Ssh.App-$VERSION.exe"
    mkdir -p out
    scp -q "$VM:$VM_HOME_FWD/repos/shh/artifacts/publish/Ssh.App.exe" "$exe" || die "no exe on the VM"
    # The exe's SHA-256 as the build VM has it: what the release and the signer get.
    hash=$(vm "(Get-FileHash -Algorithm SHA256 '$REPO_DIR\\artifacts\\publish\\Ssh.App.exe').Hash.ToLowerInvariant()" | tr -d '\r\n')
    [ "$(sha256sum "$exe" | cut -d' ' -f1)" = "$hash" ] || die "the exe that arrived is not the build VM's (${hash:-it gave no SHA-256})"
    api="$SERVER/api/v1/repos/$REPO"
    auth="Authorization: token $RELEASE_TOKEN"
    code=$(curl -s -o /dev/null -w '%{http_code}' -H "$auth" "$api/tags/$VERSION")
    [ "$code" = 200 ] || die "tag $VERSION is not on the server (HTTP $code)"
    code=$(curl -s -o /dev/null -w '%{http_code}' -H "$auth" "$api/releases/tags/$VERSION")
    if [ "$code" = 200 ]; then
        # An untested release went out first: this run (the tag push's release
        # gate) is its check, not its publish. Never overwrite.
        echo "release $VERSION already exists: not overwriting it ($SERVER/$REPO/releases/tag/$VERSION)"
        out_there=$(curl -fsS -H "$auth" "$api/releases/tags/$VERSION") || return 0
        printf '%s' "$out_there" | jq -e --arg s "Ssh.App-$VERSION.exe.sig" 'any(.assets[]; .name == $s)' >/dev/null \
            || echo "::warning::$VERSION is out but not signed: the log of the run that made it has its exe's sha256 (TOOLING.md \"Signing a release\")"
        return 0
    fi
    [ "$code" = 404 ] || die "cannot tell whether release $VERSION exists (HTTP $code)"
    text=$(release_text "$VERSION") || die "release $VERSION has no complete text"
    # After the text was fetched, so that a moved tag gives neither its text nor its exe.
    now=$(server_id "refs/tags/$VERSION")
    [ "$now" = "$SHA" ] || die "tag $VERSION moved since this run started (it was $SHA, now ${now:-gone}): nothing is published"
    # Before the release is there, so that no cut from here on leaves one the
    # signer has not heard of: its hourly check then signs it.
    echo "sha256 of the exe: $hash"
    tell_signer "$VERSION" "$hash" || echo "the signer does not answer; it is asked again at the end"
    body="Gated: built and passed the release tests on the build VM. The nightly runs all tests."
    if [ "${MODE:-full}" = build-only ]; then body="Untested: built on the build VM without running the tests (mode $MODE)."; fi
    body=$(printf '%s\n\n%s' "$text" "$body")
    answer=$(curl -fsS -H "$auth" -H 'Content-Type: application/json' \
        -d "$(jq -n --arg t "$VERSION" --arg b "$body" '{tag_name: $t, name: $t, body: $b, draft: false, prerelease: false}')" \
        "$api/releases") || die "the release could not be created"
    id=$(printf '%s' "$answer" | jq -r .id) || die "the release answer did not parse: $answer"
    [ -n "$id" ] && [ "$id" != null ] || die "the release answer has no id: $answer"
    attached=$(curl -fsS -H "$auth" -F "attachment=@$exe" "$api/releases/$id/assets?name=Ssh.App-$VERSION.exe") \
        || die "the exe upload failed"
    printf '%s' "$attached" | jq -r '"attached \(.name) (\(.size) bytes)"' \
        || die "the exe upload answer did not parse: $attached"
    # The exe's SHA-256 beside it, in sha256sum's own format, so a download
    # can be checked: `sha256sum -c`, or `Get-FileHash` against its first word.
    printf '%s  %s\n' "$hash" "Ssh.App-$VERSION.exe" > "$exe.sha256" || die "no checksum"
    attached=$(curl -fsS -H "$auth" -F "attachment=@$exe.sha256" "$api/releases/$id/assets?name=Ssh.App-$VERSION.exe.sha256") \
        || die "the checksum upload failed"
    printf '%s' "$attached" | jq -r '"attached \(.name) (\(.size) bytes)"' \
        || die "the checksum upload answer did not parse: $attached"
    echo "released $VERSION: $SERVER/$REPO/releases/tag/$VERSION"
    # Now it can sign: only the exe whose SHA-256 it was told, never just what
    # stands on the release's page.
    tries=1
    until answer=$(tell_signer "$VERSION" "$hash"); do
        if [ $tries -ge 6 ]; then
            echo "::warning::$VERSION is not signed: the signer could not be told ($answer). On the CI box, as runner: ssh signer '$VERSION $hash' (TOOLING.md \"Signing a release\")"
            return 0
        fi
        tries=$((tries + 1))
        sleep 20
    done
    echo "$answer"
}

nightly_done() { : "${SHA:?}"; printf '%s' "$SHA" > "$NIGHTLY_FILE"; echo "remembered $SHA"; }

case ${1:-} in
    resolve) resolve ;;
    start) start ;;
    stage) shift; stage "$*" ;;
    wait) wait_done ;;
    collect) collect ;;
    publish) publish ;;
    nightly-done) nightly_done ;;
    *) die "usage: gate.sh resolve|start|stage <phase>|wait|collect|publish|nightly-done" ;;
esac
