#!/bin/sh
# Run by the "check" service in docker-compose.yml.
set -eu

ask() {
    wget -qO- --header "Host: localhost" --header "X-Tenant: $school" --header "Content-Type: application/json" "$@"
}

sign_in() {
    ask --post-data "{\"username\":\"auditor@$school.example\",\"password\":\"$password\"}" \
        http://school:8080/api/auth/login 2>/dev/null | sed -n 's/.*"token":"\([^"]*\)".*/\1/p'
}

# The slots are the last record a sample school gets. A check before that would say "errors":0 for want of records.
is_filled() {
    [ -n "$token" ] && ask --header "Authorization: Bearer $token" \
        "http://school:8080/api/contents?contentType=slot-allotment&pageSize=1" 2>/dev/null | grep -q '"totalItems":[1-9]'
}

password=$(cat /app/Sample__Password)
for school in sample-one sample-two; do
    token=$(sign_in)
    tries=0
    until is_filled; do
        tries=$((tries + 1))
        if [ "$tries" -gt 36 ]; then
            echo "$school is not filled after three minutes. See: docker compose logs school" >&2
            exit 1
        fi
        [ "$tries" -gt 1 ] || echo "Waiting until $school is filled." >&2
        sleep 5
        [ -n "$token" ] || token=$(sign_in)
    done
    answer=$(ask --header "Authorization: Bearer $token" \
        "http://school:8080/api/schools/vouchers/check?schoolYear=2027&asOf=2027-10-15")
    echo "$school $(echo "$answer" | grep -o '"errors":[0-9]*,"warnings":[0-9]*')"
done
