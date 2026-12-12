#!/usr/bin/env bash
# Tests scripts/service-tutorial-check.sh without Docker.
#
# A check that has only ever passed has not been shown to check anything. Each case here builds a
# small tutorial as the script reads one, runs the script against it with TUTORIAL_STACK=0 (no
# Docker, no packing) and a stand-in curl, and requires the failure it is named for, with the reason
# the script gives. A good run is the control: it has to pass, or the failures prove nothing.
#
# The stand-in curl answers the two requests the check makes at the end, one for the journal entries
# and one for the mail, from files the case writes. The real jq reads them, so the paths the check
# uses into those answers are the ones that run. What the stand-in cannot say is whether barakoCMS and
# Mailpit answer in those shapes. The CI job is what proves that.
#
#   bash scripts/test-service-tutorial-check.sh
# shellcheck disable=SC2016
# (literal $VAR text inside fixture tutorials is the point of several cases)
set -uo pipefail

cd "$(dirname "$0")/.." || exit 1
ROOT=$PWD
CHECK=${TUTORIAL_CHECK_SCRIPT:-$ROOT/scripts/service-tutorial-check.sh}
REAL_DOC=$ROOT/docs/tutorial-night-differential.md

command -v jq >/dev/null 2>&1 || { echo "jq is needed by this test and by the check."; exit 1; }

d=$(mktemp -d)
trap 'rm -rf "$d"' EXIT
mkdir -p "$d/bin"

pass=0
fail=0
ok() { echo "  ok    $1"; pass=$((pass + 1)); }
bad() { echo "  FAIL  $1"; fail=$((fail + 1)); }
not() { ! "$@"; }
expect() { # $1 = name, then a command that must succeed
  local what=$1
  shift
  if "$@"; then ok "$what"; else bad "$what"; fi
}

# A stand-in curl: the journal list and the mail list come from the files STUB_JOURNAL and STUB_MAIL.
cat > "$d/bin/curl" <<'STUB'
#!/usr/bin/env bash
[ -z "${STUB_ORDER:-}" ] || echo "curl $*" >> "$STUB_ORDER"
for arg in "$@"; do
  case "$arg" in
    */api/workflow-runs*) echo '{"items":[]}'; exit 0 ;;
    */api/contents*) cat "$STUB_JOURNAL"; exit 0 ;;
    */api/v1/messages*) cat "$STUB_MAIL"; exit 0 ;;
  esac
done
echo "stand-in curl: a request nobody planned for: $*" >&2
exit 22
STUB
chmod +x "$d/bin/curl"

ONE_JOURNAL='{"items":[{"data":{"EntryId":"entry-1","Gross":"1600.00"}}],"totalItems":1}'
TWO_JOURNAL='{"items":[{"data":{"EntryId":"entry-1"}},{"data":{"EntryId":"entry-1"}}],"totalItems":2}'
NO_JOURNAL='{"items":[{"data":{"EntryId":"some-other-entry"}}],"totalItems":1}'
ONE_MAIL='{"total":1,"messages":[{"Subject":"Journal entry: Pay for time entry entry-1","To":[{"Address":"payroll@example.test"}]}]}'
TWO_MAILS='{"total":2,"messages":[{"Subject":"Journal entry: Pay for time entry entry-1","To":[]},{"Subject":"Journal entry: Pay for time entry entry-1","To":[]}]}'
NO_MAIL='{"total":1,"messages":[{"Subject":"A sign-in code","To":[]}]}'

# The variables the steps set for the check to read, and the tail of a good tutorial.
SETUP='BARAKO_URL=http://127.0.0.1:1
MAIL_URL=http://127.0.0.1:1
TOKEN=fixture-token-0123456789
ENTRY_ID=entry-1'

# doc <file> <step body>...: a tutorial whose command blocks are the arguments, in order.
doc() {
  local file=$1 body
  shift
  {
    echo "# A fixture tutorial"
    echo
    echo "Prose is not run."
    for body in "$@"; do
      printf '\n%s\n%s\n%s\n' '```sh step' "$body" '```'
    done
  } > "$file"
}

n=0
last_out=""
last_rc=0
# run_check <doc> <journal json> <mail json> [VAR=value ...]
run_check() {
  local doc=$1 journal=$2 mail=$3
  shift 3
  n=$((n + 1))
  printf '%s' "$journal" > "$d/journal-$n.json"
  printf '%s' "$mail" > "$d/mail-$n.json"
  last_out=$d/out-$n.txt
  env PATH="$d/bin:$PATH" TUTORIAL_STACK=0 TUTORIAL_DOC="$doc" TUTORIAL_WORK="$d/work-$n" TUTORIAL_KEEP=1 \
      TUTORIAL_WAIT_SECONDS=2 TUTORIAL_POLL_SECONDS=1 TUTORIAL_SETTLE_SECONDS=0 \
      STUB_JOURNAL="$d/journal-$n.json" STUB_MAIL="$d/mail-$n.json" "$@" \
      bash "$CHECK" > "$last_out" 2>&1
  last_rc=$?
}

# expect_fail <name>: the last run failed and said the text given as the second argument.
expect_fail() {
  if [ "$last_rc" -ne 0 ]; then
    if grep -qF -- "$2" "$last_out"; then ok "$1"; else bad "$1 (failed, but not for this reason: $2)"; sed 's/^/        /' "$last_out" | tail -8; fi
  else
    bad "$1 (the check passed)"
  fi
}

expect_pass() {
  if [ "$last_rc" -eq 0 ]; then ok "$1"; else bad "$1 (exit $last_rc)"; sed 's/^/        /' "$last_out" | tail -12; fi
}

echo "Control:"
doc "$d/good.md" "$SETUP" 'echo "second step"'
run_check "$d/good.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_pass "A_run_with_one_entry_and_one_mail_passes"
expect "The_pass_says_what_it_counted" grep -qF "The tutorial ran end to end: one journal entry, one mail" "$last_out"

echo
echo "Steps:"
doc "$d/failing.md" "$SETUP" 'false' 'echo "should not run" > "$TUTORIAL_RUN_DIR/after.txt"'
run_check "$d/failing.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_fail "A_tutorial_with_a_step_that_fails_fails_the_check" "A step failed"
expect "The_failure_names_the_step" grep -qF "Step 2 (sh step) failed" "$last_out"
expect "A_step_after_the_failed_one_does_not_run" test ! -e "$d/work-$n/run/after.txt"

cat > "$d/no-steps.md" <<'MD'
# A tutorial with nothing to run

```sh
echo "shown to the reader, not run"
```

```yaml file=compose.override.yml
services: {}
```
MD
run_check "$d/no-steps.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_fail "A_tutorial_with_no_runnable_steps_fails_the_check" "has no runnable steps"

# A page the check cannot read as written is refused with the reason, not run half way.
printf '# A page\n\n```sh step\necho one\n' > "$d/unclosed.md"
run_check "$d/unclosed.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_fail "A_block_that_is_never_closed_fails_the_check" "never closed"
printf '# A page\n\n```sh step\n%s\n```\n\n```sh file=../escape.txt\nx\n```\n' "$SETUP" > "$d/escape.md"
run_check "$d/escape.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_fail "A_file_block_that_climbs_out_of_the_folder_fails_the_check" "not a plain relative path"
printf '# A page\n\n```sh step\n%s\n```\n\n```text file=a.txt\nTUTORIAL_FILE_EOF\n```\n' "$SETUP" > "$d/eof.md"
run_check "$d/eof.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_fail "A_file_block_that_holds_the_end_marker_fails_the_check" "which ends a file block"

echo
echo "Outcome:"
run_check "$d/good.md" "$NO_JOURNAL" "$ONE_MAIL"
expect_fail "A_run_that_writes_no_journal_entry_fails_the_check" "No journal entry was written"
run_check "$d/good.md" "$TWO_JOURNAL" "$ONE_MAIL"
expect_fail "A_run_that_writes_two_fails_it" "2 journal entries were written"
run_check "$d/good.md" "$ONE_JOURNAL" "$NO_MAIL"
expect_fail "A_run_whose_email_never_arrives_fails_the_check" "No mail for the time entry arrived"
run_check "$d/good.md" "$ONE_JOURNAL" "$TWO_MAILS"
expect_fail "A_run_that_sends_two_mails_fails_it" "2 mails for the time entry arrived"

doc "$d/slow.md" "$SETUP" 'sleep 2'
run_check "$d/slow.md" "$ONE_JOURNAL" "$ONE_MAIL" TUTORIAL_BUDGET_SECONDS=1
expect_fail "A_run_over_the_budget_fails_the_check" "over the budget of 1 seconds"
run_check "$d/slow.md" "$ONE_JOURNAL" "$ONE_MAIL" TUTORIAL_BUDGET_SECONDS=900
expect_pass "The_same_run_inside_the_budget_passes"

doc "$d/never-set.md" 'echo "no variables set here"'
run_check "$d/never-set.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_fail "A_tutorial_that_never_sets_the_entry_id_fails_instead_of_counting_nothing" "The steps never set BARAKO_URL"

echo
echo "Files the image copies:"
# A file made 0600 stays 0600 through the image's COPY, and the service runs as another user.
doc "$d/locked.md" "$SETUP" '(umask 077; echo "{}" > "$TUTORIAL_RUN_DIR/appsettings.json")'
run_check "$d/locked.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_fail "A_file_only_its_owner_can_read_fails_the_check" "not readable by other users"
expect "The_failure_names_the_file" grep -qF "./appsettings.json" "$last_out"
doc "$d/locked-dir.md" "$SETUP" '(umask 077; mkdir "$TUTORIAL_RUN_DIR/src")'
run_check "$d/locked-dir.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_fail "A_folder_only_its_owner_can_enter_fails_the_check" "not readable by other users"
run_check "$d/good.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect "The_run_makes_files_other_users_can_read" test -z "$(find "$d/work-$n/run" \( -type f ! -perm -o=r \) -print)"
expect "The_secrets_file_is_private_to_its_owner" test -z "$(find "$d/work-$n/secrets.env" -perm -o=r -print)"

echo
echo "Secrets:"
doc "$d/leak.md" "$SETUP" 'echo "the token is $TOKEN"'
run_check "$d/leak.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_fail "A_secret_in_the_captured_output_fails_the_check" "The value of TOKEN appears in the captured output"
expect "The_run_registered_the_token_it_was_told_to_watch" grep -qF "fixture-token-0123456789" "$d/work-$n/secrets.env"
run_check "$d/good.md" "$ONE_JOURNAL" "$ONE_MAIL" GITHUB_ACTIONS=true
expect_pass "A_token_that_is_only_used_is_not_a_leak"
expect "The_mask_is_sent_to_the_log" grep -qF "::add-mask::fixture-token-0123456789" "$last_out"
expect "The_capture_holds_no_mask_line" not grep -qF "fixture-token-0123456789" "$d/work-$n/captured.log"

doc "$d/rand.md" "$SETUP" 'export DB_PASSWORD=$(openssl rand -hex 12)' 'echo "ready"'
run_check "$d/rand.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_pass "A_secret_made_with_openssl_rand_is_registered_and_not_printed"
registered=$(sed -n 's/^DB_PASSWORD=//p' "$d/work-$n/secrets.env" | head -1)
expect "The_value_made_by_openssl_is_the_value_registered" test "${#registered}" -eq 24

echo
echo "The page is the plan:"
# A file block is written where it says, with the bytes the page has.
cat > "$d/files.md" <<MD
# A tutorial with a file

\`\`\`sh step
$SETUP
mkdir -p project
cd project
\`\`\`

\`\`\`csharp file=src/Handler.cs
namespace Acme;
// A line with a \$ in it, and "quotes", and 'single quotes'.
\`\`\`

\`\`\`sh step
cp src/Handler.cs "\$TUTORIAL_RUN_DIR/handler-copy.cs"
\`\`\`
MD
run_check "$d/files.md" "$ONE_JOURNAL" "$ONE_MAIL"
expect_pass "A_file_block_is_written_where_the_page_says"
if [ "$(sed -n '2p' "$d/work-$n/run/handler-copy.cs" 2>/dev/null)" = "// A line with a \$ in it, and \"quotes\", and 'single quotes'." ]; then
  ok "A_file_block_keeps_its_bytes"
else
  bad "A_file_block_keeps_its_bytes"
fi

# The steps shown are the page's: every line of every command block, and every line of every file block.
show() { env TUTORIAL_DOC="$1" "${@:2}" bash "$CHECK" --show; }
real_steps=$(grep -c '^```sh step$' "$REAL_DOC")
real_files=$(grep -c '^```[a-z]* file=' "$REAL_DOC")
shown=$(show "$REAL_DOC")
shown_steps=$(printf '%s\n' "$shown" | grep -c '^# step [0-9]* (sh)$')
shown_files=$(printf '%s\n' "$shown" | grep -c '^# step [0-9]* (file ')
expect "Every_command_block_in_the_page_is_a_step ($real_steps in the page, $shown_steps shown)" test "$real_steps" -gt 0 -a "$real_steps" = "$shown_steps"
expect "Every_file_block_in_the_page_is_a_file_step ($real_files in the page, $shown_files shown)" test "$real_files" -gt 0 -a "$real_files" = "$shown_files"

# Every non-empty line a fenced command or file block holds is in what would run.
missing=0
in_run=0
while IFS= read -r line; do
  case "$line" in
    '```sh step'|'```'*' file='*) in_run=1; continue ;;
    '```'*) in_run=0; continue ;;
  esac
  [ "$in_run" = 1 ] || continue
  [ -n "$line" ] || continue
  case "$line" in 'dotnet new install BarakoCMS.Templates') continue ;; esac
  grep -qxF -- "$line" <<< "$shown" || { missing=$((missing + 1)); echo "        not shown: $line"; }
done < "$REAL_DOC"
expect "The_steps_run_are_the_steps_the_doc_shows ($missing lines missing)" test "$missing" -eq 0

# The page keeps the public install line, and a run changes that line and no other.
expect "The_doc_still_has_the_public_install_line" grep -qx 'dotnet new install BarakoCMS.Templates' "$REAL_DOC"
plain=$(show "$REAL_DOC" TUTORIAL_STACK=0)
swapped=$(show "$REAL_DOC" TUTORIAL_STACK=1)
changed=$(diff <(printf '%s\n' "$plain") <(printf '%s\n' "$swapped") | grep -c '^>')
expect "A_run_changes_only_the_install_line ($changed lines differ)" test "$changed" -eq 1
expect "The_install_line_names_the_package_the_run_packed" grep -qxF 'dotnet new install "$TUTORIAL_TEMPLATE_PACKAGE"' <<< "$swapped"

# Without the line, a run that has a package to install says so and does not carry on.
doc "$d/no-install.md" "$SETUP"
run_check "$d/no-install.md" "$ONE_JOURNAL" "$ONE_MAIL" TUTORIAL_TEMPLATE_PACKAGE=/nowhere/BarakoCMS.Templates.0.nupkg
expect_fail "A_page_that_loses_the_public_install_line_fails_the_check" "no longer holds the public install line"

# With the line, the package is what gets installed, and the other command runs as written.
cat > "$d/bin/dotnet" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$TUTORIAL_RUN_DIR/dotnet-calls.txt"
STUB
chmod +x "$d/bin/dotnet"
doc "$d/install.md" "$SETUP" 'dotnet new install BarakoCMS.Templates
dotnet new barakocms-service -n Acme.Payroll'
run_check "$d/install.md" "$ONE_JOURNAL" "$ONE_MAIL" TUTORIAL_TEMPLATE_PACKAGE=/nowhere/BarakoCMS.Templates.0.nupkg
expect_pass "A_page_with_the_install_line_runs"
calls=$(cat "$d/work-$n/run/dotnet-calls.txt" 2>/dev/null)
want="new install /nowhere/BarakoCMS.Templates.0.nupkg
new barakocms-service -n Acme.Payroll"
expect "The_package_is_installed_and_the_next_command_runs_as_written" test "$calls" = "$want"
rm -f "$d/bin/dotnet"

# The page ends by taking the stack down. The count has to come first, or it counts an empty stack.
cat > "$d/bin/docker" <<'STUB'
#!/usr/bin/env bash
echo "docker $*" >> "$STUB_ORDER"
STUB
chmod +x "$d/bin/docker"
doc "$d/down.md" "$SETUP" 'docker compose down -v'
run_check "$d/down.md" "$ONE_JOURNAL" "$ONE_MAIL" STUB_ORDER="$d/order.txt"
expect_pass "A_page_that_ends_by_taking_the_stack_down_runs"
expect "The_stack_comes_down_after_the_count_and_not_before" test "$(tail -1 "$d/order.txt")" = "docker compose down -v" -a "$(grep -c '^docker' "$d/order.txt")" = 1 -a "$(grep -c '^curl' "$d/order.txt")" -ge 2

# When the chain stops, the logs and the runs are printed while the stack is still up, before it is
# taken down. The first run printed them after, and they were empty (#1638).
doc "$d/diag.md" "$SETUP" 'touch compose.yml' 'docker compose down -v'
run_check "$d/diag.md" "$NO_JOURNAL" "$NO_MAIL" STUB_ORDER="$d/order-diag.txt"
expect_fail "A_run_with_nothing_written_fails_the_check_and_says_where_it_stopped" "No journal entry was written"
expect "The_logs_of_app_service_and_mail_are_printed" grep -qxF "docker compose logs --no-color --tail 200 app service mail" "$d/order-diag.txt"
expect "The_workflow_runs_for_the_time_entry_are_printed" grep -qF "api/workflow-runs?contentId=entry-1" "$d/order-diag.txt"
expect "The_logs_come_before_the_stack_goes_down" test "$(grep -n 'docker compose logs' "$d/order-diag.txt" | head -1 | cut -d: -f1)" -lt "$(grep -n 'docker compose down' "$d/order-diag.txt" | head -1 | cut -d: -f1)"
expect "The_where_it_stopped_section_is_in_the_output" grep -qF "=== where it stopped" "$last_out"
doc "$d/diag-step.md" "$SETUP" 'touch compose.yml' 'false'
run_check "$d/diag-step.md" "$ONE_JOURNAL" "$ONE_MAIL" STUB_ORDER="$d/order-diag2.txt"
expect_fail "A_failed_step_prints_the_logs_too" "A step failed"
expect "The_failed_step_run_has_the_logs" grep -qxF "docker compose logs --no-color --tail 200 app service mail" "$d/order-diag2.txt"
run_check "$d/down.md" "$ONE_JOURNAL" "$ONE_MAIL" STUB_ORDER="$d/order-ok.txt"
expect "A_good_run_prints_no_logs" not grep -q "docker compose logs" "$d/order-ok.txt"
rm -f "$d/bin/docker"

echo
echo "$pass passed, $fail failed"
[ "$fail" -eq 0 ]
