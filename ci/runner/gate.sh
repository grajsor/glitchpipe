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
#   gate.sh github    copy release VERSION to GitHub (PUBLIC_RELEASE_TOKEN); only ever warns
#   gate.sh github-check   say whether GitHub has the newest release and master; changes nothing
#   gate.sh nightly-done   remember the commit a green nightly ran
#   gate.sh installed REF [FOLDER]   by hand: which installed scripts are not that branch's or tag's (or which in FOLDER)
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
REQUEST="$VM_HOME\\gate-request.json"
TASK=shh-gate
KIND=gate
SERVER=https://scm.safehex.se
REPO=bmr/glitchpipe
PUBLIC_REPO=grajsor/glitchpipe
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

# start_run and follow: the run's start, and its log and phases as it runs.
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

# Release $1 is out: whether it is whole. Its files are attached after it is
# made, the .sha256 after its exe (publish), so an upload that failed
# leaves one without them, and the server has taken it for the latest release.
# Only a person deletes a release.
check_whole() {
    page=$(curl -fsS -m 30 "$SERVER/api/v1/repos/$REPO/releases/tags/$1") || die "release $1 could not be read"
    printf '%s' "$page" | jq -e --arg t "$1" \
        '[.assets[].name] as $names | any($names[] | select(endswith("-" + $t + ".exe")); . + ".sha256" as $s | any($names[]; . == $s))' >/dev/null \
        || die "release $1 is out without its exe or its .sha256: delete the release (not the tag) in Forgejo, then run this again"
}

# The scripts that are installed by hand, against the repository's at $1
# (branch/NAME or tag/NAME, as its raw address wants it). They print a line for
# each that differs or could not be looked at, and fail when there was one.
raw_file() { curl -fsS -m 30 -o "$3" "$SERVER/$REPO/raw/$1/$2" 2>/dev/null; }

box_scripts() {
    lib=${2:-$(dirname "$0")}; fresh=$(mktemp); same=0
    for script in gate.sh focus.sh follow.sh infra.sh release-notes.sh github-release.sh; do
        if ! raw_file "$1" "ci/runner/$script" "$fresh"; then
            echo "${1#*/}'s ci/runner/$script could not be fetched"; same=1
        elif ! cmp -s "$fresh" "$lib/$script"; then
            echo "the CI box's $script is not ${1#*/}'s"; same=1
        fi
    done
    rm -f "$fresh"
    return $same
}

machine_scripts() {
    have=$(vm 'foreach ($name in "gate.ps1", "focus.ps1", "probe.ps1", "infra.ps1") { "$name $((Get-FileHash -Algorithm SHA256 (Join-Path $env:USERPROFILE $name) -ErrorAction SilentlyContinue).Hash)" }') \
        || { echo "the build machine did not say which scripts it has"; return 1; }
    fresh=$(mktemp); same=0
    for script in vm-bootstrap.ps1 vm-focus.ps1 vm-probe.ps1 infra.ps1; do
        case $script in
            vm-bootstrap.ps1) name=gate.ps1 ;;
            *) name=${script#vm-} ;;
        esac
        if ! raw_file "$1" "ci/$script" "$fresh"; then
            echo "${1#*/}'s ci/$script could not be fetched"; same=1
        elif [ "$(printf '%s\n' "$have" | tr -d '\r' | awk -v n="$name" '$1 == n { print tolower($2) }')" != "$(sha256sum "$fresh" | cut -d' ' -f1)" ]; then
            echo "the build machine's $name is not ${1#*/}'s ci/$script"; same=1
        fi
    done
    rm -f "$fresh"
    return $same
}

# What one of the two finds, as warnings of the run.
warn_of() { "$@" | sed 's/^/::warning::/; s/$/ (TOOLING.md "Changing it")/'; }

# A release is not built with other scripts than its own: such a mix passes its
# tests and then publishes nothing, or no signature. The old VM's copies are
# installed by hand alone, so they only get a warning.
refuse_old_scripts() {
    old=$(mktemp); bad=
    box_scripts "tag/$1" >> "$old" || bad=yes
    if [ "$MACHINE" = laptop ]; then
        machine_scripts "tag/$1" >> "$old" || bad=yes
    else
        warn_of machine_scripts "tag/$1"
    fi
    cat "$old"; rm -f "$old"
    [ -z "$bad" ] || die "release $1 does not start with these scripts (above): install them (TOOLING.md \"Changing it\"), then run this job again; the tag stays"
}

# By hand: installed REF [FOLDER].
installed() {
    [ -n "${1:-}" ] || die "installed needs a branch or tag"
    at=branch/$1; differs=
    if is_release_tag "$1"; then at=tag/$1; fi
    box_scripts "$at" "${2:-}" || differs=yes
    [ -n "${2:-}" ] || machine_scripts "$at" || differs=yes
    [ -z "$differs" ] || return 1
    echo "all as in $1"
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
    if [ "$mode" = nightly ]; then
        warn_of box_scripts branch/master
        warn_of machine_scripts branch/master
    fi
    # The whole value, line breaks included: grep would pass it for one good line.
    case $ref in ''|*[!A-Za-z0-9._/-]*) die "bad ref '$ref'" ;; esac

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
            200) check_whole "$version"; echo "release $version is already out: its text is not checked" ;;
            404)
                refuse_old_scripts "$version"
                release_text "$version" || die "release $version has no complete text (above; TOOLING.md \"To publish a release\")" ;;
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

start() {
    : "${ID:?}" "${REF:?}" "${MODE:?}"
    start_run "@{ id = '$ID'; ref = '$REF'; sha = '${SHA:-}'; version = '${VERSION:-}'; mode = '$MODE'; heartbeat = \$true }"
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

# curl with the release token, given on its input: a command line can be read by
# every user of the container.
forgejo() { printf 'header = "Authorization: token %s"\n' "$RELEASE_TOKEN" | curl -K - "$@"; }

publish() {
    : "${ID:?}" "${SHA:?}" "${VERSION:?}" "${RELEASE_TOKEN:?RELEASE_TOKEN is not set}"
    status | grep -qx "$ID at $SHA" \
        || die "the build VM does not say that it built $SHA (its gate.ps1 is an older copy? TOOLING.md \"Changing it\")"
    name="GlitchPipe-$VERSION.exe"
    exe="out/$name"
    mkdir -p out
    scp -q "$VM:$VM_HOME_FWD/repos/shh/artifacts/publish/GlitchPipe.exe" "$exe" || die "no exe on the VM"
    # The exe's SHA-256 as the build VM has it: what the release and the signer get.
    hash=$(vm "(Get-FileHash -Algorithm SHA256 '$REPO_DIR\\artifacts\\publish\\GlitchPipe.exe').Hash.ToLowerInvariant()" | tr -d '\r\n')
    [ "$(sha256sum "$exe" | cut -d' ' -f1)" = "$hash" ] || die "the exe that arrived is not the build VM's (${hash:-it gave no SHA-256})"
    api="$SERVER/api/v1/repos/$REPO"
    code=$(forgejo -s -o /dev/null -w '%{http_code}' "$api/tags/$VERSION")
    [ "$code" = 200 ] || die "tag $VERSION is not on the server (HTTP $code)"
    code=$(forgejo -s -o /dev/null -w '%{http_code}' "$api/releases/tags/$VERSION")
    if [ "$code" = 200 ]; then
        # An untested release went out first: this run (the tag push's release
        # gate) is its check, not its publish. Never overwrite.
        check_whole "$VERSION"
        echo "release $VERSION already exists: not overwriting it ($SERVER/$REPO/releases/tag/$VERSION)"
        out_there=$(forgejo -fsS "$api/releases/tags/$VERSION") || return 0
        printf '%s' "$out_there" | jq -e '[.assets[].name] as $names | all($names[] | select(endswith(".exe")); . + ".sig" as $s | any($names[]; . == $s))' >/dev/null \
            || echo "::warning::$VERSION is out but an exe of it is not signed: the log of the run that made it has its exe's sha256 (TOOLING.md \"Signing a release\")"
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
    body="This version passed the release tests before it was published."
    if [ "${MODE:-full}" = build-only ]; then body="Untested: built on the build VM without running the tests (mode $MODE)."; fi
    body=$(printf '%s\n\n%s' "$text" "$body")
    answer=$(forgejo -fsS -H 'Content-Type: application/json' \
        -d "$(jq -n --arg t "$VERSION" --arg b "$body" '{tag_name: $t, name: $t, body: $b, draft: false, prerelease: false}')" \
        "$api/releases") || die "the release could not be created"
    id=$(printf '%s' "$answer" | jq -r .id) || die "the release answer did not parse: $answer"
    [ -n "$id" ] && [ "$id" != null ] || die "the release answer has no id: $answer"
    attached=$(forgejo -fsS -F "attachment=@$exe" "$api/releases/$id/assets?name=$name") \
        || die "the upload of $name failed"
    printf '%s' "$attached" | jq -r '"attached \(.name) (\(.size) bytes)"' \
        || die "the exe upload answer did not parse: $attached"
    # The exe's SHA-256 beside it, in sha256sum's own format, so a download
    # can be checked: `sha256sum -c`, or `Get-FileHash` against its first word.
    printf '%s  %s\n' "$hash" "$name" > "out/$name.sha256" || die "no checksum"
    attached=$(forgejo -fsS -F "attachment=@out/$name.sha256" "$api/releases/$id/assets?name=$name.sha256") \
        || die "the upload of $name.sha256 failed"
    printf '%s' "$attached" | jq -r '"attached \(.name) (\(.size) bytes)"' \
        || die "the checksum upload answer did not parse: $attached"
    # What it was built from (ci/build-record.ps1), when that is this exe's. The release goes on without it.
    record="GlitchPipe-$VERSION.build.txt"
    if scp -q "$VM:$VM_HOME_FWD/repos/shh/artifacts/publish/build.txt" "out/$record" && grep -qF "$hash" "out/$record" \
        && forgejo -fsS -m 60 -o /dev/null -F "attachment=@out/$record" "$api/releases/$id/assets?name=$record"; then
        echo "attached $record"
    else
        echo "::warning::$VERSION is out without its build record ($record)"
    fi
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

# Copies release VERSION to GitHub. The one on the server stands, whatever
# becomes of its copy: what fails here is a warning.
github() {
    : "${VERSION:?}"
    lib=$(cd "$(dirname "$0")" && pwd)
    waits=15   # 5 minutes, for the signature
    while :; do
        rc=0; said=$(timeout 840 "$lib/github-release.sh" "$VERSION" 2>&1) || rc=$?
        [ "$rc" = 3 ] && [ "$waits" -gt 0 ] || break
        waits=$((waits - 1)); sleep 20
    done
    if [ "$rc" = 0 ]; then printf '%s\n' "$said"; return 0; fi
    [ "$rc" != 124 ] || said=$(printf '%s\n%s' "$said" "the copying was stopped after 14 minutes")
    printf '%s\n' "$said" | sed '$d'
    echo "::warning::$VERSION is not on GitHub: $(printf '%s\n' "$said" | tail -n1) (TOOLING.md \"The copy on GitHub\")"
}

master_at() { timeout 30 git ls-remote "$1" refs/heads/master 2>/dev/null | awk '$2 == "refs/heads/master" { print $1 }'; }
same_master() { [ "$(master_at "$SERVER/$REPO.git")" = "$(master_at "https://github.com/$PUBLIC_REPO.git")" ]; }

# Whether GitHub has the newest release and master. Only looks: a nightly
# publishes nothing, and its step has no token.
github_check() {
    # A push takes a moment to get there.
    same_master || { sleep 60; same_master; } \
        || echo "::warning::master on GitHub is not this server's: is the mirror stuck? (TOOLING.md \"The copy on GitHub\")"
    newest=$(curl -fsS -m 30 "$SERVER/api/v1/repos/$REPO/releases/latest" | jq -r '.tag_name // empty') || newest=
    [ -n "$newest" ] || { echo "::warning::the server did not name its newest release: GitHub's was not looked at"; return 0; }
    code=$(curl -s -m 30 -o /dev/null -w '%{http_code}' "https://api.github.com/repos/$PUBLIC_REPO/releases/tags/$newest") || code=000
    case $code in
        200) echo "$newest is on GitHub" ;;
        404) echo "::warning::$newest is not on GitHub: run the workflow \"copy to github\" with it (TOOLING.md \"The copy on GitHub\")" ;;
        *) echo "::warning::cannot tell whether $newest is on GitHub (HTTP $code)" ;;
    esac
}

nightly_done() { : "${SHA:?}"; printf '%s' "$SHA" > "$NIGHTLY_FILE"; echo "remembered $SHA"; }

case ${1:-} in
    resolve) resolve ;;
    start) start ;;
    stage) shift; stage "$*" ;;
    wait) wait_done ;;
    collect) collect ;;
    publish) publish ;;
    github) github ;;
    github-check) github_check ;;
    nightly-done) nightly_done ;;
    installed) shift; installed "$@" ;;
    *) die "usage: gate.sh resolve|start|stage <phase>|wait|collect|publish|github|github-check|nightly-done|installed <ref> [folder]" ;;
esac
