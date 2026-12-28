#!/bin/sh
# github-release.sh TAG - copies a signed release, as it is, to the public
# repository on GitHub, where the app looks first (PLAN.md Updates). gate.sh
# calls it after a release, and the workflow "copy to github" by hand.
#
# Exit code 0: it is there, or was already. 3: it is not signed yet. 1: failed,
# and nobody sees anything of it: a release is a draft on GitHub until all its
# files are there and are the right ones. Running it again starts over.
#
# PUBLIC_RELEASE_TOKEN: a GitHub token that may write this repository's
# contents. Without it the script can only say that a release is there already.
set -eu

# The addresses are variables for trying this out against a stand-in.
SERVER=${SERVER:-https://scm.safehex.se}
REPO=bmr/glitchpipe
PUBLIC_API=${PUBLIC_API:-https://api.github.com}
PUBLIC_SITE=${PUBLIC_SITE:-https://github.com}
PUBLIC_REPO=grajsor/glitchpipe
PAUSE=${PAUSE:-10}   # seconds between two looks for something GitHub does not have yet
TOKEN=$(printf '%s' "${PUBLIC_RELEASE_TOKEN:-}" | tr -d ' \r\n')

die() { echo "$*" >&2; exit 1; }

tag=${1:-}
case $tag in *[!0-9.]*) tag= ;; esac   # a line break too, which grep would pass
printf '%s' "$tag" | grep -Eqx '[0-9]{6}\.[0-9]{1,5}' || die "usage: github-release.sh YYMMDD.N"

dir=$(mktemp -d)
trap 'rm -rf "$dir"' EXIT
trap 'exit 1' HUP INT TERM   # dash runs no EXIT trap for these by itself
mkdir "$dir/files"

# github WANTED WHAT CURL-ARGUMENTS: the answer is in $dir/answer, its HTTP code
# in $code; any other code than WANTED ends the script (- takes every code). The
# token goes in on curl's input: a command line can be read by every user.
github() {
    want=$1; what=$2; shift 2
    code=$({ [ -z "$TOKEN" ] || printf 'header = "Authorization: Bearer %s"\n' "$TOKEN"; } \
        | curl -sS -m 60 -K - -H 'Accept: application/vnd.github+json' -H 'X-GitHub-Api-Version: 2022-11-28' \
            -o "$dir/answer" -w '%{http_code}' "$@") || code=000
    [ "$want" = - ] || [ "$code" = "$want" ] \
        || die "$what: GitHub answered HTTP $code $(jq -r '.message // empty' "$dir/answer" 2>/dev/null || true)"
}

# The id of the ref $2 in the repository $1, or nothing.
id_of() { timeout 30 git ls-remote "$1" "$2" 2>/dev/null | awk -v ref="$2" '$2 == ref { print $1; exit }'; }

api=$PUBLIC_API/repos/$PUBLIC_REPO
github - "release $tag" "$api/releases/tags/$tag"
case $code in
    200) echo "$tag is on GitHub already"; exit 0 ;;
    404) ;;
    401) die "GitHub does not take PUBLIC_RELEASE_TOKEN: it is wrong or has run out" ;;
    *) die "cannot tell whether $tag is on GitHub (HTTP $code)" ;;
esac

curl -fsS -m 30 --retry 2 -o "$dir/release" "$SERVER/api/v1/repos/$REPO/releases/tags/$tag" || die "there is no release $tag to copy"
jq -e '[.assets[].name] as $all | [$all[] | select(endswith(".exe"))]
    | length > 0 and all(.[]; . as $exe | all(".sha256", ".sig"; ($exe + .) as $need | any($all[]; . == $need)))' "$dir/release" >/dev/null \
    || { echo "$tag is not signed yet"; exit 3; }
[ -n "$TOKEN" ] || die "there is no PUBLIC_RELEASE_TOKEN"

# The tag's own id, not only its commit: it holds the release's text as well.
mine=$(id_of "$SERVER/$REPO.git" "refs/tags/$tag")
[ -n "$mine" ] || die "the release server does not say what tag $tag is"
looks=1
until [ "$(id_of "$PUBLIC_SITE/$PUBLIC_REPO.git" "refs/tags/$tag")" = "$mine" ]; do
    [ "$looks" -lt 13 ] || die "GitHub does not have this tag $tag: is the mirror stuck?"
    looks=$((looks + 1)); sleep "$PAUSE"
done

jq -r '.assets[].name' "$dir/release" > "$dir/names"
if grep -Evq '^[A-Za-z0-9][A-Za-z0-9._-]*$' "$dir/names"; then die "a file of $tag has an odd name"; fi
while read -r name; do
    curl -fsSL -m 300 --retry 2 -o "$dir/files/$name" "$SERVER/$REPO/releases/download/$tag/$name" || die "$name could not be downloaded"
done < "$dir/names"
cd "$dir/files"
for exe in *.exe; do
    [ "$(cut -d' ' -f1 "$exe.sha256")" = "$(sha256sum "$exe" | cut -d' ' -f1)" ] || die "$exe is not the file its .sha256 names"
    [ -s "$exe.sig" ] || die "$exe.sig is empty"
done
# A record from before the history was rewritten names a commit GitHub does not have.
commit=$(id_of "$SERVER/$REPO.git" "refs/tags/$tag^{}")
for record in *.build.txt; do
    [ -f "$record" ] || continue
    grep -q "^commit ${commit:-$mine}" "$record" || { echo "$record is left out: it names another commit than the tag"; rm "$record"; }
done

# A draft has no address by its tag: it is only in the list.
github 200 "the list of releases" "$api/releases?per_page=100"
drafts=$(jq -r --arg t "$tag" '.[] | select(.draft and .tag_name == $t) | .id' "$dir/answer")
newest=$({ echo "$tag"; jq -r '.[] | select(.draft | not) | .tag_name' "$dir/answer" | grep -Ex '[0-9]{6}\.[0-9]{1,5}' || true; } \
    | sort -t. -k1,1n -k2,2n | tail -n1)
latest=false
if [ "$newest" = "$tag" ]; then latest=true; fi
for draft in $drafts; do github 204 "deleting an unfinished draft" -X DELETE "$api/releases/$draft"; done

jq '{tag_name, name, body, prerelease, draft: true}' "$dir/release" > "$dir/new"
github 201 "making the draft" --data-binary "@$dir/new" "$api/releases"
id=$(jq -r .id "$dir/answer")
upload=$(jq -r .upload_url "$dir/answer"); upload=${upload%%\{*}
for name in *; do
    github 201 "sending $name" -m 600 -X POST -H 'Content-Type: application/octet-stream' -T "$name" "$upload?name=$name"
done

# What GitHub says it has, file by file, against what was sent.
sent=$(sha256sum -- * | awk '{ print $2 " sha256:" $1 }' | LC_ALL=C sort)
looks=1
while github 200 "reading the draft" "$api/releases/$id"; jq -e 'any(.assets[]; .digest == null)' "$dir/answer" >/dev/null && [ "$looks" -lt 7 ]; do
    looks=$((looks + 1)); sleep "$PAUSE"
done
have=$(jq -r '.assets[] | "\(.name) \(.digest)"' "$dir/answer" | LC_ALL=C sort)
[ "$have" = "$sent" ] || { printf 'sent:\n%s\nGitHub has:\n%s\n' "$sent" "$have"; die "GitHub has other files than were sent, so $tag stays a draft"; }
github 200 "publishing $tag" -X PATCH -d "{\"draft\": false, \"make_latest\": \"$latest\"}" "$api/releases/$id"
jq -e '.draft == false' "$dir/answer" >/dev/null || die "GitHub still has $tag as a draft"
echo "$tag is on GitHub: $(jq -r .html_url "$dir/answer")"
