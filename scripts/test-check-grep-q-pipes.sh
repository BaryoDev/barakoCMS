#!/usr/bin/env bash
#
# Proves scripts/check-grep-q-pipes.sh refuses each way a pipe can end in grep -q, and leaves the
# forms that are safe alone. The fixtures are built from $G so this file holds no pipe into grep -q
# itself, which the check would refuse.
#
#   bash scripts/test-check-grep-q-pipes.sh

set -uo pipefail

cd "$(dirname "$0")/.."

CHECK="$PWD/scripts/check-grep-q-pipes.sh"
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
pass=0
fail=0
G=grep

# expect <description> <pass|fail> <script line>
expect() {
    local what="$1" want="$2" line="$3" dir out status
    dir=$(mktemp -d -p "$TMP")
    printf '#!/usr/bin/env bash\nset -o pipefail\n%s\n' "$line" > "$dir/case.sh"
    out=$(bash "$CHECK" "$dir" 2>&1)
    status=$?
    if { [ "$want" = pass ] && [ "$status" -eq 0 ]; } || { [ "$want" = fail ] && [ "$status" -ne 0 ]; }; then
        if [ "$want" = fail ] && ! printf '%s\n' "$out" | grep -F 'case.sh:3:' >/dev/null; then
            echo "  FAIL  $what: refused, but the output does not name case.sh:3"
            printf '%s\n' "$out" | sed 's/^/        /'
            fail=$((fail + 1)); return
        fi
        echo "  ok    $what ($want)"; pass=$((pass + 1)); return
    fi
    echo "  FAIL  $what: expected $want, exit was $status"
    printf '%s\n' "$out" | sed 's/^/        /'
    fail=$((fail + 1))
}

expect "a pipe into grep -q"                    fail "cat f | $G -q x"
expect "no space after the pipe"                fail "cat f |$G -q x"
expect "-qE"                                    fail "cat f | $G -qE 'a|b'"
expect "-Eq"                                    fail "cat f | $G -Eq 'a|b'"
expect "-qF"                                    fail "printf '%s' \"\$v\" | $G -qF -- \"\$w\""
expect "-vqE"                                   fail "cat f | $G -vqE x"
expect "-iq"                                    fail "cat f | $G -iq x"
expect "-q after another flag"                  fail "cat f | $G -E -q x"
expect "--quiet"                                fail "cat f | $G --quiet x"
expect "--silent"                               fail "cat f | $G --silent x"
expect "egrep -q"                               fail "cat f | e$G -q x"
expect "the q grep is the third stage"          fail "cat f | $G -v '#' | $G -q x"
expect "inside if"                              fail "if cat f | $G -q x; then echo y; fi"
expect "negated"                                fail "! cat f | $G -qx x"

expect "the same check without the q"           pass "cat f | $G x >/dev/null"
expect "a count"                                pass "cat f | $G -c x"
expect "grep -q on a file, no pipe"             pass "$G -q x f"
expect "grep -q on a here-string, no pipe"      pass "$G -q x <<<\"\$v\""
expect "a comment that names the pattern"      pass "# do not write cat f | $G -q x"
expect "a clustered flag that has no q"         pass "cat f | $G -Ex x >/dev/null"

# The control: scripts/ itself is clean, so a green run means the real scripts were read.
if bash "$CHECK" >/dev/null 2>&1; then
    echo "  ok    the scripts folder has no pipe into grep -q (pass)"; pass=$((pass + 1))
else
    echo "  FAIL  the scripts folder has a pipe into grep -q"
    bash "$CHECK" 2>&1 | sed 's/^/        /'
    fail=$((fail + 1))
fi

echo
echo "$pass passed, $fail failed"
[ "$fail" -eq 0 ]
