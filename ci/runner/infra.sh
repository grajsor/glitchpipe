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
SCRUB_VARS=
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
    SCRUB_VARS="$SCRUB_VARS $name"
done < "$INFRA"

# Prints its input with the loaded values hidden: a *_HOST value wherever it
# stands, a *_USER value only before an @ (a short login is an ordinary word
# too). Longer values go first, empty values are skipped, and every value is
# plain text, not a pattern.
scrub() {
    SCRUB_VARS="$SCRUB_VARS" awk '
        function swap(a, b,    t) {
            t = rule_value[a]; rule_value[a] = rule_value[b]; rule_value[b] = t
            t = rule_out[a]; rule_out[a] = rule_out[b]; rule_out[b] = t
            t = rule_kind[a]; rule_kind[a] = rule_kind[b]; rule_kind[b] = t
            t = rule_len[a]; rule_len[a] = rule_len[b]; rule_len[b] = t
        }
        BEGIN {
            n = split(ENVIRON["SCRUB_VARS"], names, " ")
            for (i = 1; i <= n; i++) {
                name = names[i]
                len = length(name)
                if (len > 5 && substr(name, len - 4) == "_HOST") kind = "host"
                else if (len > 5 && substr(name, len - 4) == "_USER") kind = "user"
                else continue
                value = ENVIRON[name]
                if (value == "") continue
                m++
                rule_value[m] = value
                rule_out[m] = "<" name ">"
                rule_kind[m] = kind
                rule_len[m] = length(value)
            }
            for (i = 1; i <= m; i++) {
                for (j = i + 1; j <= m; j++) {
                    if (rule_len[j] > rule_len[i]) swap(i, j)
                }
            }
        }
        {
            line = $0
            out = ""
            i = 1
            while (i <= length(line)) {
                found = 0
                for (j = 1; j <= m; j++) {
                    if (substr(line, i, rule_len[j]) == rule_value[j] &&
                        (rule_kind[j] == "host" || substr(line, i + rule_len[j], 1) == "@")) {
                        out = out rule_out[j]
                        i += rule_len[j]
                        found = 1
                        break
                    }
                }
                if (!found) {
                    out = out substr(line, i, 1)
                    i++
                }
            }
            print out
        }
    '
}
