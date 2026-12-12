#!/usr/bin/env bash
# Runs the service tutorial, docs/tutorial-night-differential.md, from its first command to the mail,
# and fails when a step fails, when the run does not end in exactly one journal entry and exactly one
# mail, when it takes longer than the budget, or when a secret reaches the captured output.
#
#   scripts/service-tutorial-check.sh            run it (needs Docker, and the Suite image built first)
#   scripts/service-tutorial-check.sh --show     print what would run, from the doc, and stop
#
# The commands and the edited files come from fenced blocks in the tutorial itself, so the page cannot
# drift from what CI runs:
#
#   ```sh step                 a command block, run in order in one bash shell
#   ```csharp file=PATH        a file, written to PATH (relative to the shell's directory at that point)
#
# Other blocks are shown to the reader and not run. A tutorial with no `sh step` block fails.
#
# The one line it changes is `dotnet new install BarakoCMS.Templates`, which installs from nuget.org
# for a reader. Here it installs the package this checkout packed, so the check runs the templates as
# they are in this commit. If the page loses that line, the check fails.
#
# Set up before the first command (and so not counted in the budget):
#   - the Suite image, as ghcr.io/baryodev/barako-cms:ci (CI builds it; TUTORIAL_IMAGE names another)
#   - BarakoCMS.Service.Conformance and BarakoCMS.Templates, packed into a throwaway feed
#   - a unique compose project name, and a compose file that runs the :ci image and lets Docker pick
#     the host port, so two runs on one machine do not collide
#
# Every secret is made by the tutorial's own commands, in its shell. After each step the runner
# registers the values it finds in the variables the page uses, masks them with ::add-mask:: on a
# channel that does not reach the capture, and at the end searches the capture for each of them.
#
# Knobs, all optional:
#   TUTORIAL_DOC                  the page to run (default docs/tutorial-night-differential.md)
#   TUTORIAL_BUDGET_SECONDS       fail over this many seconds, first command to mail (default 900)
#   TUTORIAL_WAIT_SECONDS         how long to wait for the entry and the mail after the last step (180)
#   TUTORIAL_POLL_SECONDS         pause between looks (3)
#   TUTORIAL_SETTLE_SECONDS       how long to wait after both exist before counting again (10)
#   TUTORIAL_STACK=0              no Docker, no packing: only the steps in the page run. The self-test
#                                 uses this with a stand-in curl.
#   TUTORIAL_TEMPLATE_PACKAGE     with TUTORIAL_STACK=0, the package the install line is changed to
#   TUTORIAL_WORK                 a directory to work in (default a temporary one, removed at the end)
#   TUTORIAL_SKIP_BUILD=1         the two projects are already built in Release (a machine that built them already)
#
# Tested by: bash scripts/test-service-tutorial-check.sh
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/.." && pwd)
DOC=${TUTORIAL_DOC:-$ROOT/docs/tutorial-night-differential.md}
BUDGET=${TUTORIAL_BUDGET_SECONDS:-900}
WAIT=${TUTORIAL_WAIT_SECONDS:-180}
POLL=${TUTORIAL_POLL_SECONDS:-3}
SETTLE=${TUTORIAL_SETTLE_SECONDS:-10}
STACK=${TUTORIAL_STACK:-1}
IMAGE=${TUTORIAL_IMAGE:-ghcr.io/baryodev/barako-cms:ci}
PUBLIC_INSTALL='dotnet new install BarakoCMS.Templates'
TEARDOWN_LINE='docker compose down -v'

SHOW=0
case "${1:-}" in
  --show) SHOW=1 ;;
  "") ;;
  *) echo "usage: $0 [--show]" >&2; exit 2 ;;
esac

for v in BUDGET WAIT POLL SETTLE; do
  case "${!v}" in ''|*[!0-9]*) echo "::error::TUTORIAL_$v must be a whole number, got '${!v}'." >&2; exit 2 ;; esac
done

[ -f "$DOC" ] || { echo "::error::The tutorial $DOC does not exist." >&2; exit 1; }

# 022, not 077: the generated project is copied into the service image, and the container runs as
# uid 1654. A file made 0600 here stays 0600 through the copy, and the service cannot read its own
# appsettings.json. Only the file that holds the secrets is made private, below. After each step the
# runner checks that nothing it made is unreadable to other users.
umask 022
WORK=${TUTORIAL_WORK:-$(mktemp -d)}
mkdir -p "$WORK"
WORK=$(cd "$WORK" && pwd)
RUN_DIR=$WORK/run
PLAN=$WORK/plan.txt
RUNNER=$WORK/runner.sh
LOG=$WORK/captured.log
SECRETS=$WORK/secrets.env
RESULT=$WORK/result.env
mkdir -p "$RUN_DIR"
(umask 077; : > "$SECRETS")

STARTED_STACK=0
TEMPLATE_PKG=${TUTORIAL_TEMPLATE_PACKAGE:-}

cleanup() {
  if [ "$STARTED_STACK" = 1 ]; then
    local compose_file
    compose_file=$(find "$RUN_DIR" -maxdepth 2 -name compose.yml 2>/dev/null | head -1)
    if [ -n "$compose_file" ]; then
      (cd "$(dirname "$compose_file")" && docker compose down -v --remove-orphans >/dev/null 2>&1) || true
    fi
  fi
  [ "${TUTORIAL_KEEP:-0}" = 1 ] || rm -rf "$WORK"
}
trap cleanup EXIT

# --- 1. read the page ---------------------------------------------------------------------------

# Writes the plan (what the reader sees, block by block) and the runner body (what runs). The two come
# from the same pass, so the plan is the runner.
# shellcheck disable=SC2016
# (the program is awk, and the $ and the quotes in it are awk's)
EXTRACT_AWK='
function fail(msg) { print "::error::" msg > "/dev/stderr"; bad = 1; exit 1 }
BEGIN { held = 0; inb = 0; kind = ""; n = 0; steps = 0; files = 0; installs = 0; term = "TUTORIAL_FILE_EOF" }
/^```/ {
  if (!inb) {
    inb = 1; kind = ""; path = ""
    c = split(substr($0, 4), p, /[ \t]+/)
    if (p[1] == "sh" && p[2] == "step" && c == 2) kind = "step"
    else for (i = 2; i <= c; i++) if (p[i] ~ /^file=/) { kind = "file"; path = substr(p[i], 6) }
    if (kind == "") next
    n++
    if (kind == "step") {
      steps++
      print "# step " n " (sh)" >> plan
      print "__step_begin " n " \"sh step\"" >> runner
    } else {
      files++
      if (path == "" || path ~ /^\// || path ~ /(^|\/)\.\.(\/|$)/ || path !~ /^[A-Za-z0-9_.\/-]+$/)
        fail("Block " n " names the file \"" path "\", which is not a plain relative path.")
      print "# step " n " (file " path ")" >> plan
      print "__step_begin " n " \"file " path "\"" >> runner
      print "mkdir -p \"$(dirname \"" path "\")\"" >> runner
      print "cat > \"" path "\" <<'"'"'" term "'"'"'" >> runner
    }
    next
  }
  if (inb) {
    inb = 0
    if (kind == "file") print term >> runner
    if (kind != "") print "__step_end" >> runner
    kind = ""
    next
  }
}
inb && kind != "" {
  line = $0
  if (kind == "file" && line == term) fail("Block " n " holds the line " term ", which ends a file block.")
  if (kind == "step" && line == public) {
    installs++
    if (replace) line = "dotnet new install \"$TUTORIAL_TEMPLATE_PACKAGE\""
  }
  print line >> plan
  # The page ends by taking the stack down. The count has to be taken first, so that line is held
  # back and run after it.
  if (kind == "step" && line == teardown) { print line >> teardownfile; print ": # held back until the count is taken" >> runner; held++ }
  else print line >> runner
}
END {
  if (bad) exit 1
  if (inb) { print "::error::A fenced block is never closed." > "/dev/stderr"; exit 1 }
  print steps, files, installs, held > counts
}
'

read_page() {
  : > "$PLAN"; : > "$RUNNER.body"; : > "$WORK/teardown.sh"
  # A real run installs the package it packs, and the path is not known until it has. The runner reads
  # it from the environment when the line runs.
  local replace=0
  if [ "$STACK" = 1 ] || [ -n "$TEMPLATE_PKG" ]; then replace=1; fi
  awk -v plan="$PLAN" -v runner="$RUNNER.body" -v counts="$WORK/counts" -v teardownfile="$WORK/teardown.sh" -v teardown="$TEARDOWN_LINE" -v public="$PUBLIC_INSTALL" -v replace="$replace" \
    "$EXTRACT_AWK" "$DOC" || exit 1
  read -r STEPS FILES INSTALLS _ < "$WORK/counts"
}

read_page

if [ "$STEPS" -eq 0 ]; then
  echo "::error::$DOC has no runnable steps. A command block has to start with \`\`\`sh step to run." >&2
  exit 1
fi

if [ "$INSTALLS" -eq 0 ]; then
  if [ -n "$TEMPLATE_PKG" ] || [ "$STACK" = 1 ]; then
    echo "::error::$DOC no longer holds the public install line \"$PUBLIC_INSTALL\" in a step, so the check cannot swap in the package it built." >&2
    exit 1
  fi
fi

if [ "$SHOW" = 1 ]; then
  cat "$PLAN"
  exit 0
fi

# --- 2. set up the stack ---------------------------------------------------------------------------

fail() { echo "::error::$1" >&2; exit 1; }

prepare_stack() {
  command -v docker >/dev/null 2>&1 || fail "docker is not installed, and the tutorial runs a compose stack."
  local compose_version oldest
  compose_version=$(docker compose version --short 2>/dev/null) || fail "docker compose is not available."
  oldest=$(printf '%s\n%s\n' "2.24.0" "${compose_version#v}" | sort -V | head -1)
  [ "$oldest" = "2.24.0" ] || fail "docker compose $compose_version is older than 2.24, which the tutorial needs."
  echo "docker compose $compose_version"

  docker image inspect "$IMAGE" >/dev/null 2>&1 \
    || fail "The image $IMAGE is not here. Build the Suite image first (CI does, in the step before this one)."

  local feed=$WORK/feed p
  mkdir -p "$feed"
  for p in BarakoCMS.Service.Conformance BarakoCMS.Templates; do
    if [ "${TUTORIAL_SKIP_BUILD:-0}" != 1 ]; then
      dotnet build "$ROOT/$p/$p.csproj" --configuration Release
    fi
    dotnet pack "$ROOT/$p/$p.csproj" --no-build --configuration Release -o "$feed"
  done
  TEMPLATE_PKG=$(find "$feed" -maxdepth 1 -name 'BarakoCMS.Templates.*.nupkg' | head -1)
  [ -n "$TEMPLATE_PKG" ] || fail "No BarakoCMS.Templates package in $feed."
  find "$feed" -maxdepth 1 -name 'BarakoCMS.Service.Conformance.*.nupkg' | grep . >/dev/null \
    || fail "No BarakoCMS.Service.Conformance package in $feed."

  # The generated project sits below RUN_DIR, so this file is the one its restore finds. It sends
  # BarakoCMS* to the feed and everything else to nuget.org, and the packages directory is this run's
  # own: a warm ~/.nuget holds a package of the same version from nuget.org, and NuGet serves a
  # cached package without asking any source.
  cat > "$RUN_DIR/NuGet.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local-feed" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local-feed">
      <package pattern="BarakoCMS*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
XML
  export NUGET_PACKAGES=$WORK/packages

  # The generated compose.yml runs the release tag of barakoCMS. This runs the image just built, and
  # leaves the host port to Docker.
  cat > "$WORK/compose.ci.yml" <<YML
services:
  app:
    image: $IMAGE
    pull_policy: never
    ports: !override
      - "127.0.0.1::8080"
YML
  export COMPOSE_PROJECT_NAME="tutorial-$$"
  export COMPOSE_FILE="compose.yml:compose.override.yml:$WORK/compose.ci.yml"

  # The template hive lives under DOTNET_CLI_HOME. A private one keeps two runs on one machine from
  # installing over each other, and keeps this run from removing a template the developer installed.
  export DOTNET_CLI_HOME=$WORK/dotnet-home DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
  mkdir -p "$DOTNET_CLI_HOME"
  STARTED_STACK=1
}

if [ "$STACK" = 1 ]; then
  prepare_stack
fi

# --- 3. the runner ------------------------------------------------------------------------------------

{
  cat <<'PRELUDE'
set -euo pipefail
cd "$TUTORIAL_RUN_DIR"

__STEP=0
__LABEL=""
__T0=""
__NAMES=(DB_PASSWORD JWT_SECRET ADMIN_PASSWORD BARAKO_SERVICE_SECRET BARAKO_SERVICE_API_KEY TOKEN)

# Records a value the tutorial made and masks it. The mask goes to file descriptor 3, which is the
# script's own output and not the capture, so the capture never holds a line with the value in it.
__register() { # name value
  local name=$1 value=$2
  [ "${#value}" -ge 8 ] || return 0
  if grep -qxF -- "$name=$value" "$TUTORIAL_SECRETS" 2>/dev/null; then return 0; fi
  printf '%s=%s\n' "$name" "$value" >> "$TUTORIAL_SECRETS"
  if [ "${GITHUB_ACTIONS:-}" = "true" ]; then printf '::add-mask::%s\n' "$value" >&3; fi
}

# The page makes its secrets with `openssl rand`. This is the same command, and it hands the value to
# __register on the way out, so the mask is up before the value is used anywhere.
openssl() {
  local out
  out=$(command openssl "$@") || return
  if [ "${1:-}" = rand ]; then __register "openssl-rand" "$out"; fi
  printf '%s\n' "$out"
}

__step_begin() {
  __STEP=$1
  __LABEL=$2
  if [ -z "$__T0" ]; then __T0=$SECONDS; fi
  printf '\n=== step %s: %s\n' "$1" "$2"
}

__step_end() {
  local name unreadable
  for name in "${__NAMES[@]}"; do __register "$name" "${!name-}"; done
  # What a step makes may be copied into an image that runs as another user. A file or folder that
  # only its owner can read there is a service that cannot start, found ten minutes later.
  unreadable=$(find . \( -type f ! -perm -o=r -o -type d ! -perm -o=x \) -print 2>/dev/null | head -5)
  if [ -n "$unreadable" ]; then
    printf '::error::After step %s, these are not readable by other users, and the service image runs as another user:\n%s\n' "$__STEP" "$unreadable"
    exit 1
  fi
}

# The secrets the run made, taken out of whatever is piped through. Everything printed below that
# came from a container goes through it.
__redact() {
  local text name value line
  text=$(cat)
  while IFS= read -r line; do
    [ -n "$line" ] || continue
    value=${line#*=}
    [ -z "$value" ] || text=${text//"$value"/<redacted>}
  done < "$TUTORIAL_SECRETS"
  printf '%s\n' "$text"
}

# Where the chain stopped, printed while the stack is still up: what runs, the end of the three logs
# that matter (barakoCMS and its outbox, the service, the mail catcher), the workflow runs for the
# time entry and the latest runs, and what the inbox holds. Only inside a project with a compose
# file, and never fails the run by itself.
__diagnose() {
  [ -f compose.yml ] || return 0
  printf '\n=== where it stopped\n'
  printf '\n--- containers\n'
  docker compose ps -a 2>&1 | __redact || true
  printf '\n--- the last 200 lines of the app, service and mail logs\n'
  docker compose logs --no-color --tail 200 app service mail 2>&1 | __redact || true
  if [ -n "${BARAKO_URL-}" ] && [ -n "${TOKEN-}" ]; then
    printf '\n--- workflow runs for the time entry\n'
    curl -sS --max-time 20 -H "Authorization: Bearer ${TOKEN}" \
        "${BARAKO_URL}/api/workflow-runs?contentId=${ENTRY_ID-}" 2>&1 | __redact || true
    printf '\n--- the latest workflow runs, any entry\n'
    curl -sS --max-time 20 -H "Authorization: Bearer ${TOKEN}" \
        "${BARAKO_URL}/api/workflow-runs?pageSize=20" 2>&1 | __redact || true
  fi
  if [ -n "${MAIL_URL-}" ]; then
    printf '\n--- the mail inbox\n'
    curl -sS --max-time 20 "${MAIL_URL}/api/v1/messages?limit=20" 2>&1 | __redact || true
  fi
  printf '\n'
}

__on_exit() {
  local rc=$1
  if [ "$rc" -ne 0 ]; then
    printf '\n::error::Step %s (%s) failed with exit code %s.\n' "$__STEP" "$__LABEL" "$rc"
    __diagnose || true
  fi
}
trap '__on_exit $?' EXIT

__number() { case "$1" in ''|*[!0-9]*) echo 0 ;; *) echo "$1" ;; esac; }

# Entries of journalEntry made for this time entry, and mails whose subject names it. The mail is
# matched by the entry's id so a stray message (a sign-in, a test send) is not counted for it.
__journal_count() {
  curl -sS --fail-with-body --max-time 20 -H "Authorization: Bearer ${TOKEN}" \
      "${BARAKO_URL}/api/contents?contentType=journalEntry&pageSize=100" \
    | jq --arg id "$ENTRY_ID" '[.items[] | select(.data.EntryId == $id)] | length'
}

__mail_count() {
  curl -sS --fail-with-body --max-time 20 "${MAIL_URL}/api/v1/messages?limit=500" \
    | jq --arg id "$ENTRY_ID" '[.messages[] | select(.Subject | contains($id))] | length'
}

__epilogue() {
  local name journal=0 mail=0 elapsed deadline
  for name in BARAKO_URL MAIL_URL TOKEN ENTRY_ID; do
    if [ -z "${!name-}" ]; then
      printf 'missing=%s\n' "$name" > "$TUTORIAL_RESULT"
      return 0
    fi
  done

  printf '\n=== waiting for the journal entry and the mail\n'
  deadline=$((SECONDS + TUTORIAL_WAIT_SECONDS))
  while :; do
    journal=$(__number "$(__journal_count 2>/dev/null || echo 0)")
    mail=$(__number "$(__mail_count 2>/dev/null || echo 0)")
    if [ "$journal" -ge 1 ] && [ "$mail" -ge 1 ]; then break; fi
    if [ "$SECONDS" -ge "$deadline" ]; then break; fi
    sleep "$TUTORIAL_POLL_SECONDS"
  done
  elapsed=$((SECONDS - __T0))

  # A second entry or a second mail from the same time out would arrive after the first. Look again.
  if [ "$journal" -ge 1 ] && [ "$mail" -ge 1 ] && [ "$TUTORIAL_SETTLE_SECONDS" -gt 0 ]; then
    sleep "$TUTORIAL_SETTLE_SECONDS"
    journal=$(__number "$(__journal_count 2>/dev/null || echo 0)")
    mail=$(__number "$(__mail_count 2>/dev/null || echo 0)")
  fi

  printf 'journal=%s\nmail=%s\nelapsed=%s\n' "$journal" "$mail" "$elapsed" > "$TUTORIAL_RESULT"
  if [ "$journal" -ne 1 ] || [ "$mail" -ne 1 ]; then __diagnose || true; fi
}

PRELUDE
  cat "$RUNNER.body"
  printf '\n__epilogue\n'
  # shellcheck disable=SC2016
  printf 'if [ -s "$TUTORIAL_TEARDOWN" ]; then printf "\\n=== taking the stack down\\n"; source "$TUTORIAL_TEARDOWN"; fi\n'
} > "$RUNNER"

# --- 4. run it -----------------------------------------------------------------------------------------

export TUTORIAL_TEARDOWN=$WORK/teardown.sh TUTORIAL_RUN_DIR=$RUN_DIR TUTORIAL_SECRETS=$SECRETS TUTORIAL_RESULT=$RESULT
export TUTORIAL_WAIT_SECONDS=$WAIT TUTORIAL_POLL_SECONDS=$POLL TUTORIAL_SETTLE_SECONDS=$SETTLE
export TUTORIAL_TEMPLATE_PACKAGE=$TEMPLATE_PKG

limit=()
if command -v timeout >/dev/null 2>&1; then limit=(timeout "$((BUDGET + WAIT + 120))"); fi

# File descriptor 3 is this script's own output. The runner sends its ::add-mask:: lines there, so
# they reach the log's masking and never the capture.
exec 3>&1
echo "Running $(basename "$DOC"): $STEPS command blocks, $FILES file blocks. Budget $BUDGET seconds."

set +e
"${limit[@]+"${limit[@]}"}" bash "$RUNNER" 2>&1 | tee "$LOG"
rc=${PIPESTATUS[0]}
set -e

# --- 5. judge it ------------------------------------------------------------------------------------------

problems=()
journal="" mail="" elapsed=""
if [ "$rc" -ne 0 ]; then
  if [ "$rc" -eq 124 ]; then
    problems+=("The tutorial did not finish inside $((BUDGET + WAIT + 120)) seconds and was stopped.")
  else
    problems+=("A step failed (exit code $rc). The log above says which.")
  fi
elif [ ! -s "$RESULT" ]; then
  problems+=("The tutorial ran to its end and left no result, so nothing was counted.")
else
  missing=$(sed -n 's/^missing=//p' "$RESULT" | head -1)
  journal=$(sed -n 's/^journal=//p' "$RESULT" | head -1)
  mail=$(sed -n 's/^mail=//p' "$RESULT" | head -1)
  elapsed=$(sed -n 's/^elapsed=//p' "$RESULT" | head -1)

  if [ -n "$missing" ]; then
    problems+=("The steps never set $missing, which the check reads to find the entry and the mail.")
  else
    case "$journal" in
      0) problems+=("No journal entry was written for the time entry.") ;;
      1) ;;
      *) problems+=("$journal journal entries were written for the time entry. Exactly one is expected.") ;;
    esac
    case "$mail" in
      0) problems+=("No mail for the time entry arrived in the capture inbox.") ;;
      1) ;;
      *) problems+=("$mail mails for the time entry arrived in the capture inbox. Exactly one is expected.") ;;
    esac
    if [ "$elapsed" -gt "$BUDGET" ]; then
      problems+=("The run took $elapsed seconds from the first command to the mail, over the budget of $BUDGET seconds.")
    fi
  fi
fi

# Each value the run made, in the capture. The message names the variable and never the value.
while IFS= read -r line; do
  [ -n "$line" ] || continue
  name=${line%%=*}
  value=${line#*=}
  [ -n "$value" ] || continue
  if grep -qF -- "$value" "$LOG"; then
    problems+=("The value of $name appears in the captured output.")
  fi
done < "$SECRETS"

if [ -n "$elapsed" ]; then
  echo
  echo "Elapsed: $elapsed seconds, first command to mail (budget $BUDGET). Journal entries: ${journal:-n/a}. Mails: ${mail:-n/a}."
  if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
    echo "Service tutorial: $elapsed seconds from the first command to the mail, budget $BUDGET." >> "$GITHUB_STEP_SUMMARY"
  fi
fi

if [ "${#problems[@]}" -gt 0 ]; then
  echo
  for problem in "${problems[@]}"; do echo "::error::$problem"; done
  exit 1
fi

echo "The tutorial ran end to end: one journal entry, one mail, $elapsed seconds."
