#!/bin/sh
# Run by the "check" service in docker-compose.yml.
set -eu

ask() {
    wget -qO- --header "Host: localhost" --header "X-Tenant: $school" --header "Content-Type: application/json" "$@"
}

for school in sample-one sample-two; do
    password=$(cat /app/Sample__Password)
    token=$(ask --post-data "{\"username\":\"auditor@$school.example\",\"password\":\"$password\"}" \
        http://school:8080/api/auth/login | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')
    answer=$(ask --header "Authorization: Bearer $token" \
        "http://school:8080/api/schools/vouchers/check?schoolYear=2027&asOf=2027-10-15")
    echo "$school $(echo "$answer" | grep -o '"errors":[0-9]*,"warnings":[0-9]*')"
done
