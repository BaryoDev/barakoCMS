#!/bin/sh
# Run by the "backup" service in docker-compose.yml. Makes one file with everything a new computer needs.
set -eu
umask 077
PGPASSWORD=$(cat /db/owner)
export PGPASSWORD

name="school-$(date +%Y-%m-%d-%H%M%S).tar"
work=$(mktemp -d)
export work
mkdir "$work/passwords"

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
[ -e "$work/copied" ] || { echo "The database could not be copied, so there is no backup." >&2; exit 1; }
[ -s "$work/counts" ] || { echo "There is nothing in this database yet, so there is no backup." >&2; exit 1; }

# The password of the database itself is left out. Each computer makes its own.
for file in /app/*; do
    case $(basename "$file") in
        ConnectionStrings__*) ;;
        *) cp "$file" "$work/passwords/" ;;
    esac
done

cd "$work"
sha256sum school.dump counts passwords/* > sums
tar -cf "/backups/.$name.part" school.dump counts sums passwords
# The file is of whoever has the folder. Where the folder was missing Docker made it, for root, so then this script says who.
owner=$(stat -c %u:%g /backups)
if [ "$owner" = 0:0 ]; then
    owner=$(stat -c %u:%g /backup.sh)
    chown "$owner" /backups
fi
chown "$owner" "/backups/.$name.part"
mv "/backups/.$name.part" "/backups/$name"

echo "Made backups/$name"
sed -n 's/^mt_doc_contents \(.*\)/It has \1 records./p' counts
echo "It holds the records of children and the passwords of this system. Keep it locked away, and not only on this computer."
