#!/bin/sh
# trigger.sh - the forced command of gltrigger's only key (the CI runner's
# pi_trigger key). The runner sends the published tag; a request file named
# after it makes glitchpipe-signer.path start the signer at once. The file
# only says "look now": the signer still checks everything itself.
tag=${SSH_ORIGINAL_COMMAND:-}
case $tag in
    [0-9][0-9][0-9][0-9][0-9][0-9].[0-9]*) ;;
    *) echo "not a YYMMDD.N tag" >&2; exit 2 ;;
esac
case $tag in
    *[!0-9.]* | *.*.*) echo "not a YYMMDD.N tag" >&2; exit 2 ;;
esac
touch "/var/lib/glitchpipe-trigger/requests/$tag" || exit 1
echo "signer nudged for $tag"
