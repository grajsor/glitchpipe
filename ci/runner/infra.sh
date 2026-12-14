#!/bin/sh
# infra.sh - loads the setup's addresses, logins and private paths from
# infra.env into the environment. Sourced by the runner scripts; the file is
# read line by line, never sourced: values hold spaces and backslashes.

INFRA=${GLITCHPIPE_INFRA:-/etc/glitchpipe/infra.env}
if [ ! -f "$INFRA" ]; then
    echo "infra.env missing at $INFRA" >&2
    exit 1
fi

CR=$(printf '\r')
while IFS= read -r line || [ -n "$line" ]; do
    line=${line%"$CR"}
    case $line in
        ''|'#'*) continue ;;
    esac
    case $line in
        *=*) ;;
        *) continue ;;
    esac
    name=${line%%=*}
    value=${line#*=}
    case $name in
        ''|[!A-Z]*|*[!A-Z0-9_]*) continue ;;
    esac
    export "$name=$value"
done < "$INFRA"
