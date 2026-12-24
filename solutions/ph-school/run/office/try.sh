#!/usr/bin/env bash
# Starts the system with its "office" server beside whatever runs already, lets three made-up computers use it, and
# removes it all again:  bash office/try.sh
# Needs Linux, Docker, jq, and port 443 free. COMPOSE_WITH names one more compose file to add.
set -euo pipefail
cd "$(dirname "$0")/.."

SERVER=192.168.77.1 BUSY=192.168.77.21 OTHER=192.168.77.22 OUTSIDE=198.51.100.21
AT=https://$SERVER
CURL=curlimages/curl:8.17.0@sha256:935d9100e9ba842cdb060de42472c7ca90cfe9a7c96e4dacb55e79e560b3ff40
work=$(mktemp -d)
wrong=0
printf 'SCHOOL_ADDRESS=%s\nCOMPOSE_PROFILES=office\nSCHOOL_PORT=18110\nSAMPLE_SCHOOLS=true\n' "$SERVER" > "$work/settings"

dc() { docker compose --env-file "$work/settings" -p ph-office-try -f docker-compose.yml ${COMPOSE_WITH:+-f "$COMPOSE_WITH"} "$@"; }
remove() {
    docker rm -f try-$BUSY try-$OTHER try-$OUTSIDE > /dev/null 2>&1 || true
    dc down --volumes > /dev/null 2>&1 || true
    docker network rm ph-office-try-lan ph-office-try-outside > /dev/null 2>&1 || true
    rm -rf "$work"
}
trap remove EXIT

is() { if [ "$2" = "$3" ]; then echo "ok       $1"; else echo "PROBLEM  $1: $2 and not $3"; wrong=1; fi; }
# "routed" keeps the address of the made-up computer, as a real one in the office keeps its own.
network() { docker network create -o com.docker.network.bridge.gateway_mode_ipv4=routed --subnet "$2.0/24" --gateway "$2.1" "$1" > /dev/null; }
computer() { docker run -d --name "try-$2" --network "$1" --ip "$2" -v "$work/school.crt:/school.crt:ro" --entrypoint sleep "$CURL" 3600 > /dev/null; }
from() { docker exec -i "try-$1" curl -s -g --max-time 20 --cacert /school.crt "${@:2}"; }
code() { from "$1" -o /dev/null -w '%{http_code}' "${@:2}" || true; }
wrong_password() { code "$1" -H 'X-Tenant: sample-one' -H 'Content-Type: application/json' -d '{"username":"nobody@sample-one.example","password":"x"}' "${@:2}" "$AT/api/auth/login"; }
many() { for _ in $(seq "$2"); do printf 'url = "%s/api/me"\noutput = /dev/null\n' "$AT"; done | from "$1" -Z --parallel-max 30 -w '%{http_code}\n' -K - "${@:3}" | sort | uniq -c | tr -s ' \n' ' '; }

network ph-office-try-lan 192.168.77
network ph-office-try-outside 198.51.100
dc up --build --detach --wait
dc cp office:/data/caddy/pki/authorities/local/root.crt "$work/school.crt"
chmod 755 "$work" && chmod 644 "$work/school.crt"
computer ph-office-try-lan $BUSY
computer ph-office-try-lan $OTHER
computer ph-office-try-outside $OUTSIDE
dc run --rm check > /dev/null

is "the page opens with the certificate" "$(code $OTHER "$AT/")" 200
is "and not without it" "$(docker exec try-$OTHER curl -s -o /dev/null -w '%{http_code} %{exitcode}' "$AT/" || true)" "000 60"
is "nothing answers without HTTPS" "$(docker exec try-$OTHER curl -s -o /dev/null -w '%{exitcode}' "http://$SERVER/" || true)" 7
is "the program itself cannot be reached" "$(docker exec try-$OTHER curl -s -o /dev/null -w '%{exitcode}' "http://$SERVER:18110/" || true)" 7
is "a wrong host is refused" "$(code $OTHER -H 'Host: another.example' "$AT/")" 000
is "also the one this computer uses itself" "$(code $OTHER -H 'Host: localhost' "$AT/")" 000
is "a wrong name gets no certificate" "$(code $OTHER --resolve "another.example:443:$SERVER" https://another.example/)" 000
for path in swagger swagger/ swagger/index.html swagger/v1/swagger.json SWAGGER/v1/swagger.json %73wagger/v1/swagger.json swagger%2Fv1/swagger.json \
    /swagger/v1/swagger.json x/../swagger/v1/swagger.json ./swagger/v1/swagger.json x/%2e%2e/swagger/v1/swagger.json; do
    is "the description of the program is closed at /$path" "$(from $OTHER --path-as-is "$AT/$path" | grep -ci 'openapi\|swagger')" 0
done
is "and it is open on this computer" "$(curl -s --noproxy '*' http://localhost:18110/swagger/v1/swagger.json | jq -r '.paths | has("/api/me")')" true
is "an address outside a private network is refused" "$(code $OUTSIDE --connect-to "$SERVER:443:198.51.100.1:443" "$AT/")" 000

password=$(docker run --rm --network none -v ph-office-try_app-passwords:/app:ro --entrypoint cat postgres:16-alpine@sha256:e7642ac3e515e24afb33f63eb6a21f3326e4c0ae6110129f5ef206ee48502c93 /app/Sample__Password)
token=$(jq -n --arg p "$password" '{username: "cashier@sample-one.example", password: $p}' | from $OTHER -H 'X-Tenant: sample-one' -H 'Content-Type: application/json' -d @- "$AT/api/auth/login" | jq -r '.token // ""')
as_cashier() { printf 'header = "Authorization: Bearer %s"\n' "$token" | from $OTHER -K - -H 'X-Tenant: sample-one' -H 'Content-Type: application/json' "$@"; }
enrolment=$(as_cashier "$AT/api/contents?contentType=enrolment&pageSize=1" | jq -r '.items[0].id')
paid=$(as_cashier -H "Idempotency-Key: $(cat /proc/sys/kernel/random/uuid)" -d '{"amount":12.34,"paidOn":"2027-07-05","receiptNumber":"TRY-1","method":"cash"}' "$AT/api/schools/enrolments/$enrolment/payments")
is "the cashier signs in and posts a payment from another computer" "$(jq -r '(.number // "nothing") | sub("[0-9]+$"; "")' <<< "$paid")" PAY-

for _ in $(seq 61); do last=$(wrong_password $BUSY); done
is "a computer that tried 61 passwords has to wait" "$last" 429
is "an address it made up does not help" "$(wrong_password $BUSY -H 'X-Forwarded-For: 192.168.77.99')" 429
is "nor does a list of them" "$(wrong_password $BUSY -H 'X-Forwarded-For: 192.168.77.98, 192.168.77.97')" 429
is "the other computer can still sign in" "$(wrong_password $OTHER)" 401
is "also when it says it is the busy one" "$(wrong_password $OTHER -H "X-Forwarded-For: $BUSY")" 401
is "too many requests are stopped" "$(many $BUSY 3000 | grep -c 429)" 1
is "and only of that computer" "$(many $OTHER 20)" " 20 401 "
for i in $(seq 61); do last=$(curl -s --noproxy '*' -o /dev/null -w '%{http_code}' -H 'X-Tenant: sample-one' -H "X-Forwarded-For: 192.168.77.$i" -H 'Content-Type: application/json' -d '{"username":"nobody@sample-one.example","password":"x"}' http://localhost:18110/api/auth/login); done
is "nobody makes up an address on this computer either" "$last" 429
exit $wrong
