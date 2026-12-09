#!/bin/sh
# Nightly PostgreSQL backup daemon.
#
# The previous version piped pg_dump straight into gzip and then checked $?,
# which is gzip's exit status, not pg_dump's. gzip succeeds on empty input, so a
# failing dump still reported "backup success" and left a 20-byte file behind.
# That is not hypothetical: the database credentials were wrong for months and
# every nightly backup was an empty gzip that claimed to be fine.
#
# So dump to a temp file, check pg_dump itself, prove the archive decompresses
# and looks like a dump, and only then publish it. A backup that fails has to
# fail loudly and leave nothing behind that looks like a backup.

set -eu

BACKUP_DIR=/backups
mkdir -p "$BACKUP_DIR"

# Everything this script writes besides the backups lives under /tmp, so the container can run with
# a read-only root file system and /tmp as a tmpfs. The job is started as `sh <file>` because a
# tmpfs may be mounted noexec.
JOB_FILE=/tmp/backup_job.sh
CRON_DIR=/tmp/crontabs

echo "Starting backup daemon"
echo "  schedule:  $BACKUP_CRON_SCHEDULE"
echo "  retention: $BACKUP_KEEP_DAYS days"

# The off-host copy (#780). Off unless BACKUP_S3_BUCKET is set, so a deployment that sets nothing
# runs exactly as before. When it is set, everything it needs is checked now, at start, so a
# missing key or a missing client stops the container here instead of failing at 02:00.
if [ -n "${BACKUP_S3_BUCKET:-}" ]; then
    echo "  offsite:   s3://$BACKUP_S3_BUCKET/${BACKUP_S3_PREFIX:-barako-backups/}"
    if [ -z "${BACKUP_S3_ACCESS_KEY:-}" ] || [ -z "${BACKUP_S3_SECRET_KEY:-}" ]; then
        echo "BACKUP FAILED [$(date)]: BACKUP_S3_BUCKET is set but BACKUP_S3_ACCESS_KEY or BACKUP_S3_SECRET_KEY is not" >&2
        exit 1
    fi
    # The image has no S3 client. curl signs S3 requests itself (--aws-sigv4), and it comes from
    # the image's own Alpine repositories. Installed only here, so a deployment without the copy
    # never reaches a package mirror.
    if ! command -v curl >/dev/null 2>&1; then
        apk add --no-cache curl >/dev/null 2>&1 || {
            echo "BACKUP FAILED [$(date)]: could not install curl for the offsite copy (apk add curl)." >&2
            echo "  The compose files run this container with a read-only root file system, which apk cannot write to." >&2
            echo "  Set BACKUP_READ_ONLY=false in .env to allow the install, or mount a curl binary at /usr/local/bin/curl." >&2
            exit 1
        }
    fi
fi

cat <<'JOB' > /tmp/backup_job.sh
#!/bin/sh
set -eu

BACKUP_DIR=/backups
# An empty database dumps to about 650 bytes, so anything under 1KB holds no data:
# the app has not created its tables yet, or something went wrong upstream.
MIN_BYTES="${BACKUP_MIN_BYTES:-1000}"
TIMESTAMP=$(date +%Y-%m-%d_%H-%M-%S)
FINAL="$BACKUP_DIR/barako_backup_$TIMESTAMP.sql.gz"
TMP="$BACKUP_DIR/.in-progress_$TIMESTAMP.sql"

fail() {
    echo "BACKUP FAILED [$(date)]: $1" >&2
    rm -f "$TMP" "$TMP.gz"
    exit 1
}

echo "Starting backup [$(date)] -> $FINAL"

# 1. Dump to a plain file, so pg_dump's own exit code is the one we check. No owners and no grants
# in the dump: a restore makes the restoring role the owner, so restores run as the app role (after
# the owner job has created the role and the extensions), and the restore stream drops the CREATE
# EXTENSION and COMMENT ON EXTENSION lines. docs/backup-and-restore.md has the commands.
PGPASSWORD="$POSTGRES_PASSWORD" pg_dump --no-owner --no-privileges \
    -h "$POSTGRES_HOST" -U "$POSTGRES_USER" -d "$POSTGRES_DB" \
    > "$TMP" || fail "pg_dump exited non-zero"

# 2. An auth failure writes nothing at all, so insist on real content.
[ -s "$TMP" ] || fail "pg_dump produced an empty file"
grep -q "PostgreSQL database dump" "$TMP" || fail "output does not look like a pg_dump"

# 3. Compress, then prove the archive is readable before trusting it.
gzip "$TMP" || fail "gzip failed"
gzip -t "$TMP.gz" || fail "the compressed archive is corrupt"

SIZE=$(wc -c < "$TMP.gz")
[ "$SIZE" -ge "$MIN_BYTES" ] || fail "archive is only ${SIZE} bytes, expected at least ${MIN_BYTES}"

# 4. Only now does it get to be called a backup.
mv "$TMP.gz" "$FINAL"
echo "Backup OK [$(date)]: $FINAL (${SIZE} bytes)"

# 5. The off-host copy, when configured. A failed upload fails the run as loudly as a bad dump,
#    keeps the local copy, and skips rotation, so the backups on this host are not thinned out
#    while none is leaving it.
if [ -n "${BACKUP_S3_BUCKET:-}" ]; then
    REGION="${BACKUP_S3_REGION:-us-east-1}"
    KEY="${BACKUP_S3_PREFIX:-barako-backups/}$(basename "$FINAL")"
    if [ -n "${BACKUP_S3_ENDPOINT:-}" ]; then
        URL="${BACKUP_S3_ENDPOINT%/}/$BACKUP_S3_BUCKET/$KEY"
    else
        URL="https://$BACKUP_S3_BUCKET.s3.$REGION.amazonaws.com/$KEY"
    fi

    # The keys go to curl in a file only this user can read, not on its command line, where
    # anyone who can list processes would see them.
    CREDENTIALS=$(mktemp)
    chmod 600 "$CREDENTIALS"
    printf 'user = "%s:%s"\n' \
        "$(printf '%s' "$BACKUP_S3_ACCESS_KEY" | sed 's/[\\"]/\\&/g')" \
        "$(printf '%s' "$BACKUP_S3_SECRET_KEY" | sed 's/[\\"]/\\&/g')" > "$CREDENTIALS"

    UPLOADED=0
    RESPONSE=$(curl -sS --fail-with-body --max-time 1800 -K "$CREDENTIALS" \
        --aws-sigv4 "aws:amz:$REGION:s3" \
        -H "x-amz-content-sha256: $(sha256sum "$FINAL" | cut -d' ' -f1)" \
        --upload-file "$FINAL" "$URL" 2>&1) && UPLOADED=1
    rm -f "$CREDENTIALS"

    if [ "$UPLOADED" != 1 ]; then
        echo "BACKUP FAILED [$(date)]: the offsite copy to s3://$BACKUP_S3_BUCKET/$KEY failed; $FINAL is kept and rotation is skipped" >&2
        echo "$RESPONSE" >&2
        exit 1
    fi
    echo "Offsite copy OK [$(date)]: s3://$BACKUP_S3_BUCKET/$KEY"
fi

# 6. Rotate only after a success, so a run of failures can never delete the last
#    good backup we have.
find "$BACKUP_DIR" -name "barako_backup_*.sql.gz" -mtime "+$BACKUP_KEEP_DAYS" -exec rm {} \;
find "$BACKUP_DIR" -name ".in-progress_*" -mtime +1 -exec rm {} \;
echo "Rotation done, keeping $BACKUP_KEEP_DAYS days"
JOB

chmod +x "$JOB_FILE"

# Run once at startup so a broken backup surfaces at deploy time rather than in
# six months, which is how the last one stayed broken.
# Wait for there to be something worth backing up.
#
# Postgres accepting connections is not the same as the schema existing. On a fresh stack this
# container starts as soon as the database is healthy, which races the API creating its tables, and
# the proof backup below then failed on every first deployment with "archive is only 368 bytes".
# Nothing was lost, but the stack had no recovery point until an operator noticed, and a failure
# logged on every first deploy teaches people to ignore this log.
#
# Asked of Postgres rather than of the API's readiness endpoint on purpose: this is the actual
# precondition, it needs no second service to be reachable, and it works against every published
# image. /health/ready would have been the tidier signal and it does not exist before 4.0.
WAIT_SECONDS="${BACKUP_SCHEMA_WAIT_SECONDS:-300}"
waited=0
schema_ready=0
# Unconditional, so the probe runs once more after the final sleep. A loop that tests the elapsed
# time first stops without asking, and a schema that appeared during that last second is missed.
while true; do
    if PGPASSWORD="$POSTGRES_PASSWORD" psql -h "$POSTGRES_HOST" -U "$POSTGRES_USER" \
        -d "$POSTGRES_DB" -tAc "select to_regclass('public.mt_doc_users') is not null" 2>/dev/null \
        | grep '^t$' >/dev/null; then
        schema_ready=1
        break
    fi

    [ "$waited" -ge "$WAIT_SECONDS" ] && break

    # The smaller of five seconds and what is left, so a configured limit is honoured rather than
    # rounded up to the next step. BACKUP_SCHEMA_WAIT_SECONDS=1 should wait one second, not five.
    remaining=$((WAIT_SECONDS - waited))
    step=5
    [ "$remaining" -lt 5 ] && step="$remaining"
    sleep "$step"
    waited=$((waited + step))
done

if [ "$schema_ready" = 1 ]; then
    echo "Application schema present after ${waited}s"
    echo "Running an initial backup to prove the configuration works"
    sh "$JOB_FILE" || echo "WARNING: the initial backup failed, see the error above"
else
    # Not fatal, and deliberately not attempted. Dumping now produces the tiny archive this wait
    # exists to avoid, so it would fail loudly for a reason already reported and teach an operator
    # to ignore this log. The schedule stays active and tonight's backup runs normally.
    echo "WARNING: no application schema after ${WAIT_SECONDS}s, so there is nothing to back up yet." >&2
    echo "         The initial backup is skipped. The nightly schedule is still active." >&2
    echo "         Check that the API started." >&2
fi

# The job's output goes to this container's own stdout, so docker logs shows it.
mkdir -p "$CRON_DIR"
echo "$BACKUP_CRON_SCHEDULE sh $JOB_FILE >> /proc/1/fd/1 2>&1" > "$CRON_DIR/root"

exec crond -f -l 2 -c "$CRON_DIR"
