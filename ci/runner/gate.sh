#!/bin/sh
# gate.sh - the CI job's steps, run by the runner on the CI container as user
# "runner" (installed to /usr/local/lib/shh-ci/gate.sh by install.sh).
#
#   gate.sh resolve   what to run: ref, version, mode, release, skip, id
#   gate.sh start     fail fast if the VM is away or busy; write the request; start shh-gate
#   gate.sh wait      until "<id> gate done", at most 45 minutes
#   gate.sh collect   copy the zip back and print the summary; fail unless green
#   gate.sh publish   copy the exe back and make the release (RELEASE_TOKEN)
#   gate.sh nightly-done   remember the commit a green nightly ran
#
# The VM side is ci/vm-bootstrap.ps1 (C:\Users\test\gate.ps1) and ci/vm-gate.ps1.
set -eu

VM=build-vm
REPO_DIR='C:\Users\test\repos\shh'
STATUS="$REPO_DIR\\artifacts\\gate.status"
SERVER=https://scm.safehex.se
REPO=bmr/shh
NIGHTLY_FILE="$HOME/last-green-nightly"
WAIT_MINUTES=45   # a gate takes about 15 minutes on the VM
BUSY_MINUTES=20   # longest wait for a hand-started gate or probe to finish

out() { echo "$1=$2" >> "${GITHUB_OUTPUT:-/dev/stdout}"; }
die() { echo "::error::$*"; echo "error: $*" >&2; exit 1; }

# Run a PowerShell script (stdin) on the VM. Write scripts with printf or a
# heredoc, never echo: dash's echo turns the \t in C:\Users\test into a tab.
# PowerShell's progress records and ssh's key-exchange notice go to stderr;
# they are shown only when the command fails.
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

# YYMMDD.N with a real date and N from 1 to 65535.
is_release_tag() {
    printf '%s' "$1" | grep -Eq '^[0-9]{6}\.[0-9]{1,5}$' || return 1
    d=${1%%.*}; n=${1#*.}
    [ "$n" -ge 1 ] && [ "$n" -le 65535 ] || return 1
    [ "$(date -d "20${d%????}-$(echo "$d" | cut -c3-4)-${d#????}" +%y%m%d 2>/dev/null)" = "$d" ]
}

resolve() {
    event=${GITHUB_EVENT_NAME:-workflow_dispatch}
    mode=full; release=false; skip=false
    case $event in
        schedule) ref=master ;;
        push) ref=${GITHUB_REF_NAME:?} ;;
        workflow_dispatch)
            ref=${INPUT_REF:-master}
            mode=${INPUT_MODE:-full}
            [ "${INPUT_PUBLISH:-false}" = true ] && release=true ;;
        *) die "unexpected trigger '$event'" ;;
    esac
    case $mode in full|build-only) ;; *) die "mode must be full or build-only, not '$mode'" ;; esac
    printf '%s' "$ref" | grep -Eq '^[A-Za-z0-9._/-]+$' || die "bad ref '$ref'"

    version=
    if is_release_tag "$ref"; then version=$ref; fi
    if [ "$event" = push ] && [ -z "$version" ]; then die "tag '$ref' is not YYMMDD.N with a real date"; fi
    if [ "$release" = true ]; then
        [ -n "$version" ] || die "publish needs a YYMMDD.N tag as the ref, not '$ref'"
        [ "$mode" = full ] || die "publish needs mode full"
    fi

    sha=$(git ls-remote "$SERVER/$REPO.git" "refs/heads/$ref" "refs/tags/$ref" | head -n1 | cut -f1)
    if [ "$event" = schedule ] && [ -n "$sha" ] && [ -f "$NIGHTLY_FILE" ] && [ "$(cat "$NIGHTLY_FILE")" = "$sha" ]; then
        skip=true
        echo "master is still $sha, which the last green nightly gated: nothing to do."
    fi

    id="${GITHUB_RUN_ID:-local}-$(date +%s)"
    echo "ref=$ref version=${version:-none} mode=$mode release=$release skip=$skip id=$id sha=${sha:-?}"
    out ref "$ref"; out version "$version"; out mode "$mode"; out release "$release"
    out skip "$skip"; out id "$id"; out sha "$sha"
}

start() {
    : "${ID:?}" "${REF:?}" "${MODE:?}"
    # No pipe here: its status would be tr's, and an unreachable VM would pass.
    state=$(vm '(Get-ScheduledTask -TaskName shh-gate).State' 2>/dev/null) \
        || die "the build VM ($VM) is unreachable"
    state=$(printf '%s' "$state" | tr -d '\r\n')
    [ -n "$state" ] || die "the build VM has no shh-gate task"

    # A gate or probe started by hand on the VM (outside Forgejo, which queues
    # its own runs) is waited for, not failed on: at most BUSY_MINUTES, so a
    # stuck task ends the job instead of hanging it.
    if [ "$state" = Running ]; then
        echo "the build VM is busy (shh-gate is running); waiting up to $BUSY_MINUTES minutes"
        deadline=$(( $(date +%s) + BUSY_MINUTES * 60 ))
        lost=0
        while [ "$state" = Running ]; do
            [ "$(date +%s)" -lt "$deadline" ] || die "the build VM stayed busy for $BUSY_MINUTES minutes"
            sleep 30
            if state=$(vm '(Get-ScheduledTask -TaskName shh-gate).State' 2>/dev/null); then
                state=$(printf '%s' "$state" | tr -d '\r\n'); lost=0
            else
                lost=$((lost + 1)); state=Running
                [ $lost -ge 4 ] && die "lost the build VM while waiting for it to be free"
            fi
        done
        echo "the build VM is free"
    fi

    vmps >/dev/null <<EOF
@{ id = '$ID'; ref = '$REF'; version = '${VERSION:-}'; mode = '$MODE' } | ConvertTo-Json | Set-Content C:\\Users\\test\\gate-request.json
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
            if printf '%s\n' "$new" | grep -q "^$ID gate done"; then return 0; fi
            if state=$(vm '(Get-ScheduledTask -TaskName shh-gate).State' 2>/dev/null) &&
                [ "$(printf '%s' "$state" | tr -d '\r\n')" != Running ]; then
                sleep 10
                status | grep -q "^$ID gate done" && return 0
                die "shh-gate stopped without a verdict for $ID"
            fi
        else
            quiet=$((quiet + 1))
            [ $quiet -ge 10 ] && die "lost the build VM for 5 minutes"
        fi
        sleep 30
    done
    vm 'Stop-ScheduledTask -TaskName shh-gate' >/dev/null 2>&1 || true
    die "no verdict after $WAIT_MINUTES minutes; shh-gate was stopped"
}

collect() {
    : "${ID:?}"
    mkdir -p out
    scp -q "$VM:C:/Users/test/repos/shh/artifacts/gate-$ID.zip" "out/gate-$ID.zip" 2>/dev/null \
        || echo "no result zip from the VM"
    vm "Get-Content '$REPO_DIR\\artifacts\\gate-summary.txt' -ErrorAction SilentlyContinue" | tr -d '\r' || true
    verdict=$(status | grep "^$ID gate done" | tail -n1)
    echo
    echo "$verdict"
    case $verdict in
        *" green") ;;
        *) die "the gate is not green: ${verdict:-no verdict}" ;;
    esac
}

publish() {
    : "${VERSION:?}" "${RELEASE_TOKEN:?RELEASE_TOKEN is not set}"
    exe="out/Ssh.App-$VERSION.exe"
    mkdir -p out
    scp -q "$VM:C:/Users/test/repos/shh/artifacts/publish/Ssh.App.exe" "$exe" || die "no exe on the VM"
    api="$SERVER/api/v1/repos/$REPO"
    auth="Authorization: token $RELEASE_TOKEN"
    code=$(curl -s -o /dev/null -w '%{http_code}' -H "$auth" "$api/tags/$VERSION")
    [ "$code" = 200 ] || die "tag $VERSION is not on the server (HTTP $code)"
    code=$(curl -s -o /dev/null -w '%{http_code}' -H "$auth" "$api/releases/tags/$VERSION")
    [ "$code" = 404 ] || die "release $VERSION already exists (HTTP $code); not overwriting it"
    id=$(curl -fsS -H "$auth" -H 'Content-Type: application/json' \
        -d "$(jq -n --arg t "$VERSION" '{tag_name: $t, name: $t, draft: false, prerelease: false}')" \
        "$api/releases" | jq -r .id)
    curl -fsS -H "$auth" -F "attachment=@$exe" "$api/releases/$id/assets?name=Ssh.App-$VERSION.exe" \
        | jq -r '"attached \(.name) (\(.size) bytes)"'
    echo "released $VERSION: $SERVER/$REPO/releases/tag/$VERSION"
}

nightly_done() { : "${SHA:?}"; printf '%s' "$SHA" > "$NIGHTLY_FILE"; echo "remembered $SHA"; }

case ${1:-} in
    resolve) resolve ;;
    start) start ;;
    wait) wait_done ;;
    collect) collect ;;
    publish) publish ;;
    nightly-done) nightly_done ;;
    *) die "usage: gate.sh resolve|start|wait|collect|publish|nightly-done" ;;
esac
