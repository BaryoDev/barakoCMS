#!/usr/bin/env bash
#
# Proves a 5.9.0 production volume upgrades to this checkout by the steps in "Upgrading" in
# docs/deploy-in-production.md.
#
#   scripts/compose-upgrade-check.sh [image]      # default ghcr.io/baryodev/barako-cms:ci
#
# The image (the one CI built, tag :ci) has to exist already. db-backup is never started on 5.9.0.
# Caddy is, before the API, so it holds 5.9.0's fixed address 10.87.51.2 and the API takes another
# one, as on a 5.9.0 host where Caddy runs. On both versions Caddy runs with DOMAIN_API=api.localhost
# and host ports Docker picks (scripts/lib-caddy-check.sh says why).
#
#   1. docker-compose.prod.yml and the Caddyfile from tag v5.9.0 and the image
#      ghcr.io/baryodev/barako-cms:5.9.0 (pulled by tag, never a fallback) start Caddy, then postgres
#      and the API, which connects as the owner
#   2. one sign-in, a content type and an item go in through the API, and the 5.9.0 job
#      (postgres-extensions, which only installs pg_stat_statements) runs
#   3. this checkout's docker-compose.prod.yml replaces the file, as an operator would copy it, and
#      the "Upgrading" blocks run (the first one stops the API) exactly as written, with two substitutions below
#   4. the volume is the same one, the job exited 0, the migrate branch that ran is the one this
#      checkout's migrations imply, the API is healthy as the app role, owns everything in
#      public, the old item reads back, and a new one is written
#   5. Caddy came back on the one address the API trusts, the API is on another, and a request
#      over HTTPS through Caddy reaches this checkout's image with the API's
#      Strict-Transport-Security header, which the API sends only when it believes Caddy's
#      X-Forwarded-Proto
#
# The two substitutions, and nothing else, differ from the docs:
#   a. `docker compose pull` is skipped, because the image is the locally built :ci tag
#   b. the last `up -d` also reads the override that changes only Caddy's host ports
# The docs' commands take no -p, so the project is set with COMPOSE_PROJECT_NAME. The stack's .env
# gets BARAKO_TAG=ci and DB_APP_PASSWORD before step 3, which is the operator's own edit and not a
# docs step, and DOMAIN_API=api.localhost on both versions in place of the operator's domain.
# Generated values are never printed.
set -euo pipefail

cd "$(dirname "$0")/.."
REPO="$PWD"
# shellcheck source=scripts/lib-db-role-check.sh
. scripts/lib-db-role-check.sh
# shellcheck source=scripts/lib-caddy-check.sh
. scripts/lib-caddy-check.sh

IMAGE="${1:-ghcr.io/baryodev/barako-cms:ci}"
TAG="${IMAGE##*:}"
OLD_TAG="5.9.0"
OLD_REF="v5.9.0"
OLD_IMAGE="ghcr.io/baryodev/barako-cms:$OLD_TAG"
PROJECT="compose-upgrade-$$"
WORK="$(mktemp -d)"
STACK="$WORK/stack"
LOGS="$(mktemp)"
OVERRIDE="$WORK/caddy-ports.yml"
mkdir "$STACK"
write_caddy_ports_override "$OVERRIDE"

DB_PASSWORD_VALUE="up-db-$(openssl rand -hex 16)"
APP_PASSWORD="up-app-$(openssl rand -hex 16)"
JWT_VALUE="$(openssl rand -hex 32)"
ADMIN_PASSWORD_VALUE="Ci-$(openssl rand -hex 8)-Aa1!"
SECRET_VALUES=("$DB_PASSWORD_VALUE" "$APP_PASSWORD" "$JWT_VALUE" "$ADMIN_PASSWORD_VALUE")

export COMPOSE_PROJECT_NAME="$PROJECT"
DC=(docker compose -p "$PROJECT" --project-directory "$STACK" -f "$STACK/docker-compose.prod.yml" -f "$OVERRIDE")
dc() { "${DC[@]}" "$@"; }
CHECK_DB=barako_cms
CHECK_API=app

cleanup() {
  dc down -v --remove-orphans >/dev/null 2>&1 || true
  rm -rf "$WORK"
  rm -f "$LOGS"
}
trap cleanup EXIT

step() { printf '\n=== %s\n' "$1"; }
fail() {
  printf '\nFAILED: %s\n' "$1" >&2
  dc logs --no-color --tail 60 app db-backup postgres postgres-extensions caddy 2>&1 | redact >&2 || true
  exit 1
}

# The limit a step gets where timeout exists.
limit=""
! command -v timeout > /dev/null || limit="timeout 600"

write_env() { # <tag> <with the app role password: yes|no>
  grep -v '^DOMAIN_API=' "$REPO/.env.prod.example" > "$STACK/.env"
  cat >> "$STACK/.env" <<ENV
DOMAIN_API=$CADDY_HOST
BARAKO_TAG=$1
DB_PASSWORD=$DB_PASSWORD_VALUE
JWT_KEY=$JWT_VALUE
ADMIN_PASSWORD=$ADMIN_PASSWORD_VALUE
BACKUP_CRON_SCHEDULE=* * * * *
BACKUP_SCHEMA_WAIT_SECONDS=120
ENV
  if [ "$2" = yes ]; then printf 'DB_APP_PASSWORD=%s\n' "$APP_PASSWORD" >> "$STACK/.env"; fi
}

wait_ready() { # <seconds>: polls /health/ready through the curl container, for an image with no probe
  local deadline=$((SECONDS + $1)) resp
  while [ "$SECONDS" -lt "$deadline" ]; do
    resp="$(api_call GET /health/ready 2>/dev/null || true)"
    [ "$(api_status "$resp")" != "200" ] || return 0
    sleep 3
  done
  return 1
}

wait_healthy() { # <seconds> <service>...
  local deadline=$((SECONDS + $1)) svc status
  shift
  for svc in "$@"; do
    while :; do
      status="$(docker inspect -f '{{.State.Health.Status}}' "$(dc ps -q "$svc")" 2>/dev/null || true)"
      [ "$status" != "healthy" ] || break
      [ "$SECONDS" -lt "$deadline" ] || return 1
      sleep 3
    done
  done
}

proxy_ip() { # <service>: its address on the proxy network, empty when it is not running there
  local id
  id="$(dc ps -q "$1")"
  [ -n "$id" ] || return 0
  docker inspect -f "{{with index .NetworkSettings.Networks \"${PROJECT}_proxy\"}}{{.IPAddress}}{{end}}" "$id"
}

login() { # prints the access token
  local resp
  resp="$(printf '{"username":"admin","password":"%s"}' "$ADMIN_PASSWORD_VALUE" | api_call POST /api/auth/login)" \
    || fail "could not reach the API to sign in"
  [ "$(api_status "$resp")" = "200" ] || fail "the admin could not sign in (status $(api_status "$resp"))"
  TOKEN="$(api_body "$resp" | json_field accessToken)"
  [ -n "$TOKEN" ] || TOKEN="$(api_body "$resp" | json_field token)"
  [ -n "$TOKEN" ] || fail "the sign-in response holds no token"
}

create_item() { # <title>: prints the new item's id
  local resp id
  resp="$(printf '{"contentType":"upgrade_proof","status":1,"sensitivity":0,"data":{"Title":"%s"}}' "$1" \
    | api_call POST /api/contents "$TOKEN")" || fail "could not reach the API to write an item"
  case "$(api_status "$resp")" in 200|201) ;; *) fail "writing an item returned status $(api_status "$resp"): $(api_body "$resp" | redact | head -c 600)" ;; esac
  id="$(api_body "$resp" | json_field id)"
  [ -n "$id" ] || fail "the new item's response holds no id"
  printf '%s' "$id"
}

step "the v5.9.0 tag and image"
if ! git rev-parse -q --verify "refs/tags/$OLD_REF" > /dev/null; then
  git fetch --depth=1 --no-tags origin "+refs/tags/$OLD_REF:refs/tags/$OLD_REF" > /dev/null 2>&1 \
    || fail "tag $OLD_REF is missing here and could not be fetched"
fi
git show "$OLD_REF:docker-compose.prod.yml" > "$STACK/docker-compose.prod.yml" \
  || fail "tag $OLD_REF is missing docker-compose.prod.yml"
git show "$OLD_REF:Caddyfile" > "$STACK/Caddyfile" || fail "tag $OLD_REF is missing the Caddyfile"
docker pull "$OLD_IMAGE" > /dev/null 2>&1 || fail "the image $OLD_IMAGE could not be pulled, so the tag is missing from the registry"
printf 'using %s and %s\n' "$OLD_REF" "$OLD_IMAGE"

step "the migrate branch this checkout implies"
# What --status exits on a database only the 5.9.0 API has started, from the code:
#  - The API's first start on an empty database runs MigrationLedger.BaselineIfFreshAsync
#    (BarakoCommandExtensions.ReconcileMigrationLedgerAsync, before the schema exists). It writes a
#    baselined row for every migration that build ships. 5.9.0 has the same call.
#  - MigrationCommand.StatusAsync exits status.Current ? 0 : 1. Current needs a row for every shipped
#    migration, keyed by owner/version/name. MigrationLedger.StateOf keeps a baselined row's state even
#    when the file's checksum differs, so an edited file does not change the exit code.
#  - So the exit is 1 when this checkout ships a migration path that 5.9.0 did not.
#    Byte identity is stricter than needed, so it is not used. The embedded set leaves out tenancy/,
#    removed/ and rollback-*.sql (barakoCMS.csproj).
#  - It is also 1 when this build declares a table or function 5.9.0 never created. Only the build
#    knows its tables, so that part is read from the "pending    create" lines --status prints.
EXPECT_STATUS=0
while IFS= read -r f; do
  case "$f" in migrations/tenancy/*|migrations/removed/*|*/rollback-*) continue ;; esac
  case "$f" in *.sql) ;; *) continue ;; esac
  if ! git cat-file -e "$OLD_REF:$f" 2> /dev/null; then
    printf 'ships a migration %s did not: %s\n' "$OLD_REF" "$f"
    EXPECT_STATUS=1
  fi
done < <(git ls-files migrations)
printf 'expected db-migrate --status exit code: %s\n' "$EXPECT_STATUS"

step "starting the 5.9.0 stack: Caddy, then postgres and the API, which connects as the owner"
write_env "$OLD_TAG" no
# Caddy first, so it holds its fixed address before the API takes the lowest free one.
$limit "${DC[@]}" up -d --no-deps caddy > /dev/null 2>&1 || fail "the 5.9.0 caddy did not start"
$limit "${DC[@]}" up -d postgres app > /dev/null 2>&1 || fail "the 5.9.0 stack did not start"
wait_ready 240 || fail "the 5.9.0 API did not answer /health/ready within 240 seconds"
old_caddy_ip="$(proxy_ip caddy)"
old_app_ip="$(proxy_ip app)"
printf 'proxy network: caddy %s, app %s\n' "${old_caddy_ip:-none}" "${old_app_ip:-none}"
[ "$old_caddy_ip" = "10.87.51.2" ] || fail "the 5.9.0 caddy is at '${old_caddy_ip:-none}', not its fixed 10.87.51.2"
[ -n "$old_app_ip" ] && [ "$old_app_ip" != "$old_caddy_ip" ] || fail "the 5.9.0 API has no address of its own on the proxy network"

step "5.9.0 content goes in through the API"
login
resp="$(printf '%s' '{"name":"upgrade_proof","displayName":"Upgrade proof","fields":[{"name":"Title","displayName":"Title","type":"text","isRequired":true,"validationRules":{}}]}' \
  | api_call POST /api/content-types "$TOKEN")" || fail "could not reach the API to create a content type"
case "$(api_status "$resp")" in 200|201) ;; *) fail "creating the content type returned status $(api_status "$resp"): $(api_body "$resp" | redact | head -c 600)" ;; esac
OLD_ITEM="$(create_item "written on 5.9.0")"

step "5.9.0's job runs, and the API's sessions are the owner's"
$limit "${DC[@]}" run --rm -T postgres-extensions > /dev/null 2>&1 || fail "the 5.9.0 postgres-extensions job failed"
( APP_ROLE=postgres; assert_api_sessions_use_app_role ) || fail "the 5.9.0 API is not connected as the owner"
misowned="$(owner_sql "$MISOWNED_SQL")" || fail "could not read the owners in public"
[ -n "$misowned" ] || fail "public is already owned by the app role, so the upgrade would prove nothing"
VOLUME="${PROJECT}_postgres_prod_data"
volume_before="$(docker volume inspect -f '{{.Name}} {{.CreatedAt}}' "$VOLUME")" || fail "volume $VOLUME not found"

step "bring in this checkout's files, as an operator does; the docs' own first block stops the API"
cp "$REPO/docker-compose.prod.yml" "$STACK/docker-compose.prod.yml"
cp "$REPO/Caddyfile" "$STACK/Caddyfile"
cp -R "$REPO/scripts" "$STACK/scripts"
write_env "$TAG" yes
printf 'copied into the stack folder: docker-compose.prod.yml, Caddyfile, scripts/\n'
printf 'rewrote .env with BARAKO_TAG=%s and DB_APP_PASSWORD (an operator edit, not a docs step)\n' "$TAG"
printf 'COMPOSE_PROJECT_NAME=%s (the docs commands take no -p)\n' "$PROJECT"

step "the Upgrading blocks, from docs/deploy-in-production.md"
python3 -I - "$REPO/docs/deploy-in-production.md" "$WORK" "$OVERRIDE" <<'PY' || fail "the Upgrading section does not have the shape this check expects"
import re, shlex, sys
doc, out, override = sys.argv[1], sys.argv[2], sys.argv[3]
text = open(doc, encoding="utf-8").read()
start = text.index("\n## Upgrading\n")
end = text.index("\n### Upgrading past 4.0.2", start)
# The bundle step at the top of the section is a ```sh block, so it is not one of the four.
blocks = re.findall(r"```bash\n(.*?)```", text[start:end], re.S)
if len(blocks) != 4:
    sys.exit("expected 4 bash blocks, found %d" % len(blocks))
pull = "docker compose -f docker-compose.prod.yml pull\n"
if blocks[0].count(pull) != 1:
    sys.exit("expected one pull line in the first block")
blocks[0] = blocks[0].replace(pull, "")
up = "docker compose -f docker-compose.prod.yml up -d\n"
for i in (2, 3):
    if blocks[i].count(up) != 1:
        sys.exit("expected one up -d line in block %d" % (i + 1))
    blocks[i] = blocks[i].replace(up, "docker compose -f docker-compose.prod.yml -f %s up -d\n" % shlex.quote(override))
for i, b in enumerate(blocks, 1):
    open("%s/doc-block-%d.sh" % (out, i), "w").write(b)
PY
printf 'substitution a: "docker compose pull" is skipped, the image is the locally built :%s tag\n' "$TAG"
printf 'substitution b: the last "up -d" also reads an override that changes only Caddy'"'"'s host ports\n'

run_block() { # <n>: runs doc-block-<n>.sh in the stack folder, prints its output without secrets
  local rc=0
  (cd "$STACK" && $limit bash "$WORK/doc-block-$1.sh" > "$LOGS" 2>&1) || rc=$?
  redact < "$LOGS"
  return "$rc"
}

step "block 1: stop the API, run the job"
run_block 1 || true
job_rc="$(sed -n 's/^job exit code: //p' "$LOGS" | tail -1)"
[ "$job_rc" = "0" ] || fail "the job exit code is '${job_rc:-missing}', the docs say to carry on only at 0"

step "block 2: db-migrate --status"
status_rc=0
run_block 2 || status_rc=$?
printf 'db-migrate --status exit code: %s\n' "$status_rc"
if grep -qE '^[[:space:]]*pending +create ' "$LOGS"; then
  printf 'this build declares schema objects 5.9.0 did not create, so --status lists them and exits 1\n'
  EXPECT_STATUS=1
fi
case "$status_rc" in
  0) branch=3; printf 'branch: --status exited 0, so db-assert and up\n' ;;
  1) branch=4; printf 'branch: --status exited 1, so db-migrate, db-assert and up\n' ;;
  *) fail "db-migrate --status exited $status_rc, which the docs do not cover" ;;
esac
[ "$status_rc" = "$EXPECT_STATUS" ] || fail "--status exited $status_rc but this checkout's migrations imply $EXPECT_STATUS"

step "block $branch"
run_block "$branch" || fail "block $branch of the Upgrading section failed"

step "the volume is the same one"
volume_after="$(docker volume inspect -f '{{.Name}} {{.CreatedAt}}' "$VOLUME")" || fail "volume $VOLUME is gone"
[ "$volume_after" = "$volume_before" ] || fail "volume $VOLUME was replaced during the upgrade"

step "the API and db-backup are healthy on this checkout's image"
wait_healthy 240 app db-backup || fail "app or db-backup did not become healthy within 240 seconds"
running_image="$(docker inspect -f '{{.Config.Image}}' "$(dc ps -q app)")"
[ "$running_image" = "$IMAGE" ] || fail "the app runs '$running_image', not $IMAGE"

step "the app role runs the API and owns everything in public, and the owner job stays idempotent"
check_app_role_runtime

step "the 5.9.0 item reads back and a new one is written"
login
resp="$(api_call GET "/api/contents/$OLD_ITEM" "$TOKEN")" || fail "could not reach the API to read the old item"
[ "$(api_status "$resp")" = "200" ] || fail "the old item returned status $(api_status "$resp")"
api_body "$resp" | grep -F "written on 5.9.0" >/dev/null || fail "the old item does not hold what 5.9.0 wrote"
NEW_ITEM="$(create_item "written after the upgrade")"
resp="$(api_call GET "/api/contents/$NEW_ITEM" "$TOKEN")" || fail "could not reach the API to read the new item"
api_body "$resp" | grep -F "written after the upgrade" >/dev/null || fail "the new item does not read back"

step "Caddy is back on the one address the API trusts, and the API is on another"
caddy_id="$(dc ps -q caddy)"
[ -n "$caddy_id" ] || fail "caddy is not running after the upgrade"
trusted="$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$(dc ps -q app)" | sed -n 's/^ForwardedHeaders__KnownProxies__0=//p')"
caddy_ip="$(proxy_ip caddy)"
app_ip="$(proxy_ip app)"
printf 'proxy network: caddy %s, app %s, the API trusts %s\n' "${caddy_ip:-none}" "${app_ip:-none}" "${trusted:-none}"
[ -n "$caddy_ip" ] && [ "$caddy_ip" = "$trusted" ] || fail "caddy is at '${caddy_ip:-none}' but the API trusts '${trusted:-none}'"
[ -n "$app_ip" ] && [ "$app_ip" != "$caddy_ip" ] || fail "the API has no address of its own on the proxy network"

step "a request over HTTPS through Caddy reaches this checkout's image"
https_port="$(dc port caddy 443 | sed 's/.*://' || true)"
case "$https_port" in ''|*[!0-9]*) fail "could not read caddy's https host port ('$https_port')" ;; esac
caddy_root_cert "$caddy_id" "$WORK/caddy-root.crt" \
  || fail "caddy has no local root certificate under /data/caddy/pki/authorities/local"
expected_sha="$(image_build_sha "$IMAGE")"
# In CI the image is built with its commit, so "unknown" there would let any image pass.
[ "$expected_sha" != "unknown" ] || [ -z "${CI:-}" ] || fail "the image $IMAGE has no BARAKO_BUILD_SHA, so the check cannot tell it from 5.9.0"
code=""
for _ in $(seq 1 20); do
  if code="$(caddy_tls_curl "$WORK/caddy-root.crt" "$https_port" -D "$WORK/tls-headers.txt" -o "$WORK/tls-body.json" \
      -w '%{http_code}' "https://$CADDY_HOST:$https_port/health/build")"; then
    break
  fi
  code=""
  sleep 2
done
[ -n "$code" ] || fail "no HTTPS answer from caddy that verifies against its own root certificate"
[ "$code" = "200" ] || fail "https://$CADDY_HOST/health/build answered $code, not 200"
body_is_build_sha "$WORK/tls-body.json" "$expected_sha" \
  || fail "the body from https://$CADDY_HOST/health/build is not the sha $expected_sha, so the request did not reach this image"
printf 'https://%s/health/build: 200, sha %s\n' "$CADDY_HOST" "$expected_sha"
# The API sends it only for a request it sees as HTTPS, which here means it believed Caddy's
# X-Forwarded-Proto, so it trusts the address Caddy came back on.
tr -d '\r' < "$WORK/tls-headers.txt" | grep -iE '^strict-transport-security: max-age=[1-9]' \
  || fail "the HTTPS response has no Strict-Transport-Security header, so the API did not trust Caddy's address"

printf '\nall checks passed\n'
