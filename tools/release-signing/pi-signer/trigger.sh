#!/bin/sh
# trigger.sh - the forced command of gltrigger's only key (the CI runner's
# pi_trigger key). The runner sends the published tag and the SHA-256 of the exe
# it built; an empty request file named after both makes glitchpipe-signer.path
# start the signer at once, which signs that file and no other.
set -f
# shellcheck disable=SC2086 # the words are wanted
set -- ${SSH_ORIGINAL_COMMAND:-}
bad() { echo "not a YYMMDD.N tag and its exe's SHA-256" >&2; exit 2; }
[ $# -eq 2 ] || bad
case $1 in
    [0-9][0-9][0-9][0-9][0-9][0-9].[0-9]*) ;;
    *) bad ;;
esac
case $1 in
    *[!0-9.]* | *.*.* | ????????????*?) bad ;;
esac
case $2 in
    *[!0-9a-f]*) bad ;;
esac
[ ${#2} -eq 64 ] || bad
touch "/var/lib/glitchpipe-trigger/requests/$1_$2" || exit 1
echo "the signer was told: $1 $2"
