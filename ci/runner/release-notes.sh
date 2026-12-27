#!/bin/sh
# release-notes.sh - a release's text: a summary of every change since the last
# release. It lives in the release's tag, and gate.sh publishes no tag without
# it (TOOLING.md "To publish a release").
#
#   release-notes.sh draft [commit]        a line for each change since the last release
#   release-notes.sh tag <tag> <file> [commit]   check the text and make the tag; pushes nothing
#   release-notes.sh page <tag>            check the tag's text; print it as the release page has it
#
# A change is one step on master: a merge, or a commit made there. The text is
# free, but every change must stand in the square brackets that end a "- " line,
# alone or with others; the page shows the line without them:
#
#   - Files: a copy has a row of its own with a progress line. [83050925]
#   - Not visible in the app: build scripts and plans. [29c96e9d, ed4236a8]
#
# Runs in the current git repository, which has the tags. LAST_RELEASE=<tag>
# is used instead of asking the server.
set -eu

LATEST=https://scm.safehex.se/api/v1/repos/bmr/shh/releases/latest

fail() { echo "error: $*" >&2; exit 1; }

# The newest published release: a tag whose run failed is not one, so its
# changes are still to be told.
last_release() {
    if [ -z "${LAST_RELEASE:-}" ]; then
        answer=$(curl -fsS -m 30 "$LATEST") || fail "could not ask the server for the last release"
        LAST_RELEASE=$(printf '%s' "$answer" | sed -n 's/.*"tag_name":"\([^"]*\)".*/\1/p')
        [ -n "$LAST_RELEASE" ] || fail "the server's answer names no last release"
    fi
    git rev-parse -q --verify "refs/tags/$LAST_RELEASE^{commit}" >/dev/null \
        || fail "the last release's tag $LAST_RELEASE is not here: git fetch --tags"
}

# The changes up to commit $1, newest first: 8 digits each.
changes() { git rev-list --first-parent "refs/tags/$LAST_RELEASE..$1" | cut -c1-8; }

draft() {
    for c in $(changes "$1"); do git log -1 --format="- ? %s [$c]" "$c"; done
}

# A release holds everything the last one had, and the app offers only a higher
# number: tag $1 on commit $2.
follows_last() {
    git merge-base --is-ancestor "refs/tags/$LAST_RELEASE" "$2" \
        || fail "$(git rev-parse --short=8 "$2") is not built on the last release, $LAST_RELEASE: a release is made on master"
    day=${1%%.*}; last_day=${LAST_RELEASE%%.*}
    [ "$day" -gt "$last_day" ] || { [ "$day" -eq "$last_day" ] && [ "${1#*.}" -gt "${LAST_RELEASE#*.}" ]; } \
        || fail "$1 is not a higher number than the last release, $LAST_RELEASE"
}

# The text in file $1 names every change up to commit $2, and nothing else.
check() {
    all=$(changes "$2" | tr '\n' ' ')
    [ -n "$all" ] || fail "nothing changed since $LAST_RELEASE"
    bad=0
    for c in $all; do
        grep -Eq "^- .{15,}\[([0-9a-f]{8}, ?)*$c(, ?[0-9a-f]{8})*\]\$" "$1" && continue
        echo "not in the text: $(git log -1 --format="$c %s" "$c" | cut -c1-150)" >&2
        bad=1
    done
    for c in $(grep -Eo '\[[0-9a-f]{8}(, ?[0-9a-f]{8})*\]$' "$1" | tr -d '[],'); do
        case " $all" in *" $c "*) ;; *) echo "not a change since $LAST_RELEASE: $c" >&2; bad=1 ;; esac
    done
    if grep -q '^- ? ' "$1"; then
        echo "still as drafted ('- ? '): $(grep -c '^- ? ' "$1") line(s) to write" >&2
        bad=1
    fi
    [ $bad = 0 ] || fail "the release's text must sum up every change since $LAST_RELEASE"
}

make_tag() {
    [ -f "$2" ] || fail "no file $2"
    last_release
    follows_last "$1" "$3"
    check "$2" "$3"
    # whitespace: git would otherwise drop every line that starts with #.
    git tag -a --cleanup=whitespace -F "$2" "$1" "$3"
    echo "tag $1 made on $(git rev-parse --short=8 "$1^{commit}"); push it to release: git push origin $1"
}

page() {
    kind=$(git cat-file -t "refs/tags/$1" 2>/dev/null) || fail "there is no tag $1"
    [ "$kind" = tag ] || fail "tag $1 has no text: make it with ci/runner/release-notes.sh tag"
    last_release
    follows_last "$1" "$1^{commit}"
    text=$(mktemp)
    trap 'rm -f "$text"' EXIT
    git for-each-ref --format='%(contents)' "refs/tags/$1" | tr -d '\r' > "$text"
    check "$text" "$1^{commit}"
    sed -E 's/ *\[[0-9a-f]{8}(, ?[0-9a-f]{8})*\]$//' "$text"
    printf '\n`Ssh.App-%s.exe` is the same file as `GlitchPipe-%s.exe`, under its old name, for copies that update themselves.\n' "$1" "$1"
}

case ${1:-}:$# in
    draft:1 | draft:2) last_release; draft "${2:-HEAD}" ;;
    tag:3 | tag:4) make_tag "$2" "$3" "${4:-HEAD}" ;;
    page:2) page "$2" ;;
    *) fail "usage: release-notes.sh draft [commit] | tag <tag> <file> [commit] | page <tag>" ;;
esac
