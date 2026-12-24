# Read by restore.sh, and run before every start of the school. A restore puts the database in its place in one moment and the
# passwords right after it. When it was stopped before that moment its half is taken away, and when after, the rest is done.
ask() { psql -X -q -At -v ON_ERROR_STOP=1 "$@"; }
PGPASSWORD=$(cat /db/owner)
export PGPASSWORD PGOPTIONS="-c client_min_messages=warning"

# Leaves the name of the backup in $finished when there was something to do. The order matters: without school_restored no
# other restore can come to its moment, and school_replaced is there until the passwords are.
finish() {
    finished=
    ask -d postgres -c "DROP DATABASE IF EXISTS school_restored WITH (FORCE)" || return 1
    replaced=$(ask -d postgres -c "SELECT count(*) FROM pg_database WHERE datname = 'school_replaced'") || return 1
    if [ "$replaced" = 0 ]; then
        rm -f /app/.*.restored
        return
    fi
    for staged in /app/.*.restored; do
        [ -e "$staged" ] || continue
        target=${staged#/app/.}
        mv "$staged" "/app/${target%.restored}" || return 1
    done
    sync
    finished=$(ask -d postgres -c "SELECT coalesce(shobj_description(oid, 'pg_database'), 'a backup') FROM pg_database WHERE datname = 'school'") || return 1
    ask -d postgres -c "DROP DATABASE IF EXISTS school_replaced WITH (FORCE)" || return 1
}
