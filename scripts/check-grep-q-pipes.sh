#!/usr/bin/env bash
# Refuses a script that pipes into `grep -q`.
#
# grep -q exits at its first match. The command upstream can then get SIGPIPE when it writes its
# next block, and under `set -o pipefail` that turns a passing check into a failure, at random. It
# failed a CI run on "dast-scan.sh does not call dast_delete_reports" with the match right there.
# Read the whole stream instead: drop the q and send the output to /dev/null.
#
#   bash scripts/check-grep-q-pipes.sh [dir]      # dir defaults to scripts
#
# A grep -q that reads a file named on its own command line has no pipe in front of it and is fine.
# Comment lines are skipped. Covers grep, egrep and fgrep, and -q or --quiet or --silent, alone or
# inside a cluster such as -qE, -Eq or -vqE.
set -uo pipefail

cd "$(dirname "$0")/.."
dir="${1:-scripts}"

pattern='\|[[:space:]]*[ef]?grep([[:space:]]+-[^[:space:]]*)*[[:space:]]+(-[a-zA-Z]*q[a-zA-Z]*|--quiet|--silent)([[:space:]]|$)'

hits=$(find "$dir" -name '*.sh' -type f -print0 | sort -z \
    | xargs -0 grep -HnE "$pattern" 2>/dev/null \
    | grep -vE '^[^:]+:[0-9]+:[[:space:]]*#' || true)

if [ -n "$hits" ]; then
    echo "A pipe ends in grep -q:"
    echo ""
    echo "$hits"
    echo ""
    echo "grep -q exits at its first match, the command before it can get SIGPIPE, and pipefail reports"
    echo "that as a failure. Drop the q and end the grep with >/dev/null."
    exit 1
fi
