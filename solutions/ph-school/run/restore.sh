#!/bin/sh
# Run by the "restore" service in docker-compose.yml. Nothing is changed until the whole backup is read back and counted.
set -eu
umask 077
stop() {
    echo "$1" >&2
    echo "Nothing was changed." >&2
    exit 1
}
# Whatever stops this leaves no half of a backup behind.
clean() {
    rm -f /app/.*.restored
    ask -d postgres -c "DROP DATABASE IF EXISTS school_restored"
}
ask() { psql -X -q -At -v ON_ERROR_STOP=1 "$@"; }

PGPASSWORD=$(cat /db/owner)
export PGPASSWORD PGOPTIONS="-c client_min_messages=warning"
name=
replace=
for word in "$@"; do
    case $word in
        --replace) replace=yes ;;
        -*) stop "There is no option $word. The only one is --replace." ;;
        *) name=$(basename "$word") ;;
    esac
done
[ -n "$name" ] || stop "Say which backup, such as: docker compose run --rm restore school-2027-06-14-170000.tar"
[ -f "/backups/$name" ] || stop "There is no $name in the backups folder."

work=$(mktemp -d)
cd "$work"
tar -xf "/backups/$name" 2>/dev/null && sha256sum -c -s sums 2>/dev/null || stop "$name is damaged or is not a backup of this system."

[ "$(ask -c "SELECT count(*) FROM pg_stat_activity WHERE usename = 'school_app'")" = 0 ] ||
    stop "The school is running. Stop it first: docker compose stop school"
tables=$(ask -c "SELECT count(*) FROM pg_class WHERE relnamespace = 'public'::regnamespace AND relkind = 'r'")
[ "$tables" = 0 ] || [ -n "$replace" ] ||
    stop "This computer already has a school. To throw away what is there now and put the backup in its place, say --replace at the end."

# Restored beside the old one, so a failure half way leaves the old one as it was.
trap clean EXIT
ask -d postgres -c "DROP DATABASE IF EXISTS school_restored" -c "CREATE DATABASE school_restored TEMPLATE template0"
pg_restore --dbname=school_restored --no-owner --no-privileges --exit-on-error --single-transaction school.dump ||
    stop "The backup could not be read back."
ask -d school_restored -f /counts.sql > restored
cmp -s counts restored || stop "The records that came back are not as many as were backed up."
DB_APP_USER=school_app DB_APP_PASSWORD=$(cat /db/app) psql -X -q -v ON_ERROR_STOP=1 -d school_restored -f /db-app-role.sql > role.log 2>&1 ||
    stop "The restored records could not be given to the program: $(tail -n 1 role.log)"
ask -d school_restored -c "ANALYZE"

for file in passwords/*; do
    cp "$file" "/app/.$(basename "$file").restored"
done
chown 1654:1654 /app/.*.restored
ask -d postgres -c "DROP DATABASE IF EXISTS school_replaced" \
    -c "BEGIN; ALTER DATABASE school RENAME TO school_replaced; ALTER DATABASE school_restored RENAME TO school; COMMIT" ||
    stop "The database is in use, so the backup was not put in its place."
for file in passwords/*; do
    mv "/app/.$(basename "$file").restored" "/app/$(basename "$file")"
done
ask -d postgres -c "DROP DATABASE school_replaced"

echo "Restored $name, and every table has as many rows as when it was made."
sed -n 's/^mt_doc_contents \(.*\)/It has \1 records./p' restored
echo "The passwords are those of the backup: docker compose run --rm passwords"
if [ "$(ask -c "SELECT count(*) FROM mt_doc_contents WHERE tenant_id = 'sample-one'")" = 0 ]; then
    echo "It has no sample schools. Set SAMPLE_SCHOOLS to false before you start it, or they are added to it."
fi
echo "Now start it: docker compose up --build --detach --wait"
