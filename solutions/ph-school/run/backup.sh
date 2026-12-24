#!/bin/sh
# Run by the "backup" service in docker-compose.yml. Makes one file with everything a new computer needs.
set -eu
umask 077
stop() {
    echo "$1 So there is no new backup." >&2
    exit 1
}
free() { df -Pk "$1" | awk 'NR == 2 { print int($4 / 1024) }'; }

name="school-$(date +%Y-%m-%d-%H%M%S).tar"
part="/backups/.$name.part"
# What a killed one left, which is hidden and full of records.
rm -f /backups/.school-*.tar.part
trap 'rm -rf "$part" "${work:-}"' EXIT
trap 'stop "It was stopped."' INT TERM HUP

last=$(ls -t /backups/school-*.tar 2> /dev/null | head -n 1)
last=$(($(stat -c %s "$last" 2> /dev/null || echo 0) / 1048576 + 1))
[ "$(free /backups)" -ge $last ] || stop "The disk of the backups folder has $(free /backups) MB free, and the last backup took $last MB."
[ "$(free /tmp)" -ge $last ] || stop "The disk where Docker keeps its files has $(free /tmp) MB free, and the last backup took $last MB."

PGPASSWORD=$(cat /db/owner)
export PGPASSWORD
[ "$(psql -X -At -d postgres -c "SELECT count(*) FROM pg_database WHERE datname = 'school_replaced'")" = 0 ] ||
    stop "A restore was stopped before its end, and the passwords are not yet those of the records. Start the school first, which finishes it."

work=$(mktemp -d)
export work
mkdir "$work/passwords"
echo "$(cat /version) $(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' /core)" > "$work/version"
psql -X -At -c "SELECT pg_database_size('school')" > "$work/size"

# The rows are counted in the same moment the copy is of, so people can go on working.
psql -X -q -At -v ON_ERROR_STOP=1 <<'SQL'
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SELECT pg_export_snapshot() AS snapshot \gset
\setenv snapshot :snapshot
\! pg_dump --format=custom --snapshot="$snapshot" --file="$work/school.dump" && touch "$work/copied"
\o | cat > "$work/counts"
\i /counts.sql
\o
COMMIT;
SQL
[ -e "$work/copied" ] || stop "The database could not be copied. The disk where Docker keeps its files has $(free /tmp) MB free."
[ -s "$work/counts" ] || stop "There is nothing in this database yet."

# The password of the database itself is left out. Each computer makes its own.
for file in /app/*; do
    case $(basename "$file") in
        ConnectionStrings__*) ;;
        *) cp "$file" "$work/passwords/" ;;
    esac
done

cd "$work"
sha256sum version size counts passwords/* school.dump > sums
needed=$(($(du -sk . | cut -f 1) / 1024 + 1))
[ "$(free /backups)" -ge $needed ] || stop "It needs $needed MB in the backups folder, and that disk has $(free /backups) MB free."
tar -cf "$part" version size sums counts passwords school.dump || stop "It could not be written into the backups folder."
# The file is of whoever has the folder. Where the folder was missing Docker made it, for root, so then this script says who.
owner=$(stat -c %u:%g /backups)
if [ "$owner" = 0:0 ]; then
    owner=$(stat -c %u:%g /backup.sh)
    chown "$owner" /backups
fi
chown "$owner" "$part"
mv "$part" "/backups/$name"

echo "Made backups/$name"
sed -n 's/^mt_doc_contents \(.*\)/It has \1 records./p' counts
echo "It holds the records of children and the passwords of this system. Keep it locked away, and not only on this computer."
