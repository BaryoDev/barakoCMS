#!/bin/sh
# Run by the "restore" service in docker-compose.yml. Nothing is changed until the whole backup is read back and counted.
set -euo pipefail
umask 077
. /finish.sh
state="Nothing was changed."
stop() {
    printf '%s\n' "$@" "$state" >&2
    exit 1
}
part() { tar -xOf "$file" "$1"; }
free() { df -Pk "$1" | awk 'NR == 2 { print int($4 / 1024) }'; }
no_room() {
    stop "There is not enough room on this computer to put $name back. It needs $1, and $(free /school-data) MB are free." \
        "The backup itself is good, so keep it. Make room on the disk where Docker keeps its files, and type the same again."
}
# Whatever stops this leaves no half of a backup behind.
clean() {
    trap '' INT TERM HUP
    if ! finish; then
        echo "The database did not answer. What is left of this is put right at the next start or restore." >&2
    elif [ -n "$finished" ]; then
        echo "The backup was in its place already, so this was finished: $finished" >&2
    elif [ -n "$stopped" ]; then
        echo "$state" >&2
    fi
}
tell() {
    ask -c "SELECT 'It has ' || count(*) || ' records.' FROM mt_doc_contents"
    echo "The passwords are those of the backup: docker compose run --rm passwords"
    if [ "$(ask -c "SELECT count(*) FROM mt_doc_contents WHERE tenant_id = 'sample-one'")" = 0 ]; then
        echo "It has no sample schools. Set SAMPLE_SCHOOLS to false before you start it, or they are added to it."
    fi
    echo "Now start it: docker compose up --build --detach --wait"
}
# The checksums are in the backup itself. Read without unpacking, so this takes no room.
whole() {
    sums=$(part sums) || return 1
    for must in school.dump counts; do
        printf '%s\n' "$sums" | grep -q "  $must\$" || return 1
    done
    printf '%s\n' "$sums" | while read -r sum member; do
        [ "$(part "$member" | sha256sum)" = "$sum  -" ] || exit 1
    done
}
later() { [ "$1" != "$2" ] && [ "$(printf '%s\n%s\n' "$1" "$2" | sort -V | tail -n 1)" = "$1" ]; }

name=
replace=
stopped=
for word in "$@"; do
    case $word in
        --replace) replace=yes ;;
        -*) stop "There is no option $word. The only one is --replace." ;;
        *) name=$(basename "$word") ;;
    esac
done
[ -n "$name" ] || stop "Say which backup, such as: docker compose run --rm restore school-2027-06-14-170000.tar"

finish || stop "The database did not answer."
if [ -n "$finished" ]; then
    echo "An earlier restore was stopped just before its end. It is finished now, with the records and the passwords of $finished."
    state="This computer has the school of $finished."
    if [ -z "$replace" ]; then
        [ "$finished" = "$name" ] || [ "$finished" = "a backup" ] || stop "To put $name in its place, say --replace at the end."
        tell
        exit
    fi
fi

file=/backups/$name
[ -f "$file" ] || stop "There is no $name in the backups folder."
trouble=$(cat "$file" 2>&1 > /dev/null) ||
    stop "$name could not be read from this disk (${trouble#cat: }), so nobody knows yet whether it is good. Keep it, and copy it here again."
ours=$(cat /version) core=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' /core)
made=$(part version 2> /dev/null) || made=0
if later "${made% *}" "$ours" || later "${made#* }" "$core"; then
    stop "$name was made by a newer version of this system than the one in this folder, which could read its records wrongly." \
        "The backup itself is not the trouble, so keep it. Get the version it was made with or a newer one, and type the same again."
fi
whole 2> /dev/null || stop "$name is damaged, or it is not a backup of this system. Try another copy of it."

[ "$(ask -c "SELECT count(*) FROM pg_stat_activity WHERE usename = 'school_app'")" = 0 ] ||
    stop "The school is running. Stop it first: docker compose stop school"
tables=$(ask -c "SELECT count(*) FROM pg_class WHERE relnamespace = 'public'::regnamespace AND relkind = 'r'")
[ "$tables" = 0 ] || [ -n "$replace" ] ||
    stop "This computer already has a school. To throw away what is there now and put the backup in its place, say --replace at the end."

# Restored beside the old one, so a failure half way leaves the old one as it was. The database keeps what it writes in its
# own log too, up to 1 GB.
size=$(part size 2> /dev/null) || size=0
size=$((size / 1048576 + 1))
[ "$size" = 1 ] || needed=$((size + (size < 1024 ? size : 1024) + 50))
[ "${needed:-0}" -le "$(free /school-data)" ] || no_room "about $needed MB"
trap clean EXIT
trap 'stopped=yes; echo "It was stopped." >&2; exit 130' INT TERM HUP
work=$(mktemp -d) && cd "$work" && part counts > counts && tar -xf "$file" passwords ||
    stop "The small files of $name could not be unpacked. About 1 MB of room is needed where Docker keeps its files. The backup itself is good, so keep it."
ask -d postgres -c "CREATE DATABASE school_restored TEMPLATE template0" || stop "The database could not begin."
echo "COMMENT ON DATABASE school_restored IS :'name'" | ask -d postgres -v name="$name"
trouble=$(part school.dump | pg_restore --dbname=school_restored --no-owner --no-privileges --exit-on-error --single-transaction 2>&1) || {
    case $trouble in *"No space left"*) no_room "${needed:-perhaps $(($(stat -c %s "$file") / 1048576 * 10 + 50))} MB or more" ;; esac
    stop "The records could not be put back: $(printf '%s\n' "$trouble" | grep -m 1 -o 'ERROR: .*' || echo "the database stopped answering")"
}
ask -d school_restored -f /counts.sql > restored
cmp -s counts restored || stop "The records that came back are not as many as were backed up."
role=$(DB_APP_USER=school_app DB_APP_PASSWORD=$(cat /db/app) psql -X -q -v ON_ERROR_STOP=1 -d school_restored -f /db-app-role.sql 2>&1) ||
    stop "The restored records could not be given to the program: $(printf '%s\n' "$role" | tail -n 1)"
ask -d school_restored -c "ANALYZE"

for file in passwords/*; do
    cp "$file" "/app/.$(basename "$file").restored"
done
chown 1654:1654 /app/.*.restored
sync
# In this one moment the backup takes the place of what was there. From here on it can only be finished: see finish.sh.
ask -d postgres -c "DROP DATABASE IF EXISTS school_replaced" \
    -c "BEGIN; ALTER DATABASE school RENAME TO school_replaced; ALTER DATABASE school_restored RENAME TO school; COMMIT" ||
    stop "The database is in use, so the backup was not put in its place."
state="The records are in their place, and the passwords are not yet. Type the same again to finish it."
finish || stop "The database did not answer."
trap - EXIT

echo "Restored $name, and every table has as many rows as when it was made."
tell
