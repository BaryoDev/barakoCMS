#!/usr/bin/env bash
# Puts a nightly backup back. It replaces everything entered since that backup, and asks before it does.
#
#   ./restore.sh                      lists the backups kept here
#   ./restore.sh <name or file>       restores one of them, or a file you copied back
set -euo pipefail
cd "$(dirname "$0")"

export COMPOSE_FILE=compose.yml COMPOSE_ENV_FILES=settings.txt DB_APP_USER=barako_app
list() { docker compose exec -T db-backup sh -c 'ls -1 /backups/*.sql.gz 2>/dev/null' | sed 's|.*/||'; }

[ -f settings.txt ] || { echo "settings.txt is not here. The stack needs it."; exit 1; }
if [ $# -eq 0 ]; then
  echo "Backups kept here:"
  list
  exit 0
fi

file=$1
if [ ! -f "$file" ]; then
  mkdir -p restore
  docker compose cp "db-backup:/backups/$(basename "$file")" "restore/$(basename "$file")"
  file="restore/$(basename "$file")"
fi
exec ../../../scripts/restore-db.sh "$file"
