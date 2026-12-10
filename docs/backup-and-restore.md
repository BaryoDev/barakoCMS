# Backup and restore

barakoCMS does not back itself up. The database is yours, and so is the backup. This page is what
runs, where it writes, and how to restore, with the restore proved rather than assumed.

`scripts/restore-check.sh` runs this whole procedure in CI on every pull request: it takes a backup
with the same script the deployments run, destroys the database, restores it, and boots the app
against the result.

## What runs

Every deployment path takes a nightly backup that is checked before it is published.

| Deployment | Service | Database | Where backups go |
| --- | --- | --- | --- |
| `docker-compose.yml` (development) | `app` | `barako_cms` | `./backups` on the host |
| `docker-compose.prod.yml` | `app` | `${DB_NAME:-barako_cms}` | the `postgres_prod_backups` volume |
| `quickstart/docker-compose.yml` | `api` | `${DB_NAME:-barakocms}` | the `backups` volume |
| `k8s/` | Deployment `barako-cms` | `barako_cms` | the `barako-backups` PVC |

The three compose stacks run `scripts/backup-cron.sh`. The quickstart runs its own copy,
`quickstart/scripts/backup-cron.sh`, because that folder is meant to be copied out of the
repository; `scripts/check-quickstart-backup-script.sh` fails CI when the two differ. The Kubernetes
CronJob carries the same logic inline, because a CronJob has no repository to mount; if you change
one, change both.

Defaults: 02:00 daily, 14 days retained in production and 7 elsewhere. Override with
`BACKUP_CRON_SCHEDULE` and `BACKUP_KEEP_DAYS`.

**The service name, database name and backup location all differ between these stacks.** That is
why the restore section below is split by deployment rather than given once: a restore command
copied from the wrong row silently targets the wrong database.

## A backup is not a tenant export

The nightly backup is the whole database, for restoring the deployment. It is not how one tenant leaves.
`POST /api/tenants/{handle}/exports` writes one tenant's rows and file bytes into a zip archive, with a
manifest of what is and is not in it, for moving or handing over that tenant (see
`docs/tenant-export-import.md`). The archive is not a backup of the deployment: it leaves out secrets, the
event history and other tenants, and it expires after `Tenants:Export:RetentionHours`.

## Copying each backup off the host

`/backups` lives on the same host as Postgres, so losing the host, its disk or the volume takes the
database and every retained backup with it. The compose stacks can copy each backup, once it has
passed its checks, to S3-compatible storage somewhere else. It is off unless `BACKUP_S3_BUCKET` is
set, and a stack that sets nothing runs exactly as before.

| Variable | Meaning |
| --- | --- |
| `BACKUP_S3_BUCKET` | The bucket. Setting it turns the copy on. |
| `BACKUP_S3_PREFIX` | Prepended to each file name. Default `barako-backups/`. |
| `BACKUP_S3_REGION` | Default `us-east-1`. |
| `BACKUP_S3_ENDPOINT` | For R2 or a self-hosted store, such as `https://<account>.r2.cloudflarestorage.com`. Left empty for AWS. |
| `BACKUP_S3_ACCESS_KEY`, `BACKUP_S3_SECRET_KEY` | The key the copy is written with. Both are required once the bucket is set. |

How it behaves:

- The backup container has no S3 client, so with the bucket set it installs `curl` from its own
  Alpine repositories when it starts, and signs requests with curl's built-in SigV4. A host that
  cannot reach those repositories stops the container at start, with `BACKUP FAILED` naming the
  reason, rather than failing at 02:00.
- A failed upload fails the run the same way a bad dump does: `BACKUP FAILED` in the log and a
  non-zero exit. The local copy is kept, and rotation is skipped for that run, so the backups on
  the host are not thinned out while none is leaving it.
- The keys are handed to curl in a file only the container's user can read, never on its command
  line.
- Retention off the host is the bucket's job, not the script's. The script never deletes anything
  there.
- Each archive goes up in one request, which S3 caps at 5 GB. A compressed dump past that needs a
  different tool.
- Without `BACKUP_S3_ENDPOINT` the AWS address is `https://<bucket>.s3.<region>.amazonaws.com`, so a
  bucket name with dots in it fails the certificate check. Use a name without dots, or set
  `BACKUP_S3_ENDPOINT=https://s3.<region>.amazonaws.com`, which addresses it by path.
- `BACKUP_S3_PREFIX` cannot be empty; set it to the folder you want, ending in `/`.

**Use a separate bucket, or at least a separate prefix, and a key that can only write.** If the app
host is compromised, a key that can delete the off-host copies is a key that removes your recovery.
On AWS, a policy that allows uploading and nothing else:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": "s3:PutObject",
      "Resource": "arn:aws:s3:::my-barako-backups/barako-backups/*"
    }
  ]
}
```

Turn on versioning on the bucket too, so even an overwrite under the same name keeps the earlier
object. R2 and most self-hosted stores have an equivalent: an API token or key scoped to object
write on that bucket.

A lifecycle rule then decides how long the copies are kept. For example, 90 days on AWS:

```json
{
  "Rules": [
    {
      "ID": "expire-barako-backups",
      "Filter": { "Prefix": "barako-backups/" },
      "Status": "Enabled",
      "Expiration": { "Days": 90 },
      "NoncurrentVersionExpiration": { "NoncurrentDays": 90 }
    }
  ]
}
```

```bash
aws s3api put-bucket-lifecycle-configuration --bucket my-barako-backups --lifecycle-configuration file://lifecycle.json
```

To restore from the copy, download the object and feed it to the restore steps below exactly as a
local archive. `scripts/offsite-backup-check.sh` does that in CI against SeaweedFS: it uploads a
backup, restores the uploaded copy into a new database and counts the rows, then checks that a
refused upload fails the run and keeps the local archive.

Google Cloud Storage speaks the S3 API with HMAC keys and may work with `BACKUP_S3_ENDPOINT` set
to `https://storage.googleapis.com`, but that has not been tested. Check an upload and a restore
against a real bucket before relying on it. The Kubernetes CronJob in `k8s/` does not have the copy.

## Why the script is not `pg_dump | gzip`

Because that reports success when it has failed. `gzip` succeeds on empty input, and in a pipeline
its exit code is the one you get, so a dump that could not connect leaves a 20-byte archive and a
green log. That is not hypothetical here: the credentials were wrong for months and every nightly
backup was an empty gzip claiming to be fine.

So the script dumps to a plain file first, checks `pg_dump`'s own status, requires the result to
exceed a minimum size, greps it for the `PostgreSQL database dump` header, gzips it, tests that the
archive decompresses, and only then moves it to its final name. A failed run leaves nothing behind
that looks like a backup. Rotation happens only after a success, so a bad night never deletes the
last good copy.

## Restoring

Stop the application first. A restore into a database the app is writing to will not be the database
you backed up.

The target must be empty. The dump creates every object, and the restore stops at the first statement
that fails, so a populated database stops it at the first `CREATE`. Each block below drops the
database and creates it again, owned by the same user, before it restores. That deletes what is in
it now.

Check the archive before the drop. Each block starts with a check that the file decompresses and
starts with the `PostgreSQL database dump` header, because the drop cannot be undone and a restore
of an empty or truncated archive would leave an empty database and still look like it worked. Run the
restore pipe in a shell with `set -o pipefail` so a failing `gunzip` fails the command. If the
restore fails after the drop, leave the application stopped and run the block again with the same
file. Starting the application on an empty database makes new empty tables and a new admin.

The dump is taken with `--no-owner --no-privileges`, so it names no role, and whoever runs the
restore owns what it creates. In the production and quickstart stacks the restore runs as the app
role, in this order:

1. Stop the API.
2. Drop and create the database.
3. Run only the owner job, `run --rm --no-deps postgres-extensions`. It creates the app role and the
   extensions in the empty database.
4. Restore as the app role: the stream drops the `CREATE EXTENSION` and `COMMENT ON EXTENSION` lines
   (the job has done both), and `PGOPTIONS='-c role=<app role>'` makes every statement run as the
   app role. The filter also drops the dump's lines for schema `extensions` (`CREATE SCHEMA`,
   `ALTER SCHEMA`, `COMMENT ON SCHEMA`, `GRANT` and `REVOKE`), because the job owns that schema and
   created it, and it covers archives made before this change. Comments on other objects stay.
5. `docker compose up -d`, which starts the API.

A dump of a database where someone installed `vector` in `public` by hand does not restore a column
typed `public.vector(n)`: the stream drops the `CREATE EXTENSION` line, and the owner job installs the
extension in schema `extensions`. `scripts/restore-db.sh` and `scripts/restore-check.sh` print a
warning when the dump's header has `vector` in `public`. Before taking the backup, run
`ALTER EXTENSION vector SET SCHEMA extensions;` on the source, after the owner job has run there so the schema exists.

With the AI module on a pgvector database, the dump holds `barako_ai_embedding_vectors_<N>`: its
`extensions.vector(N)` column, its tenant and type index and its tenant policy. They restore the same way, as long
as the owner job installed `vector` before the restore. `scripts/restore-check.sh` runs on the pgvector
image and proves it with a row, the index and the policy. Without the owner job's `vector` the restore
fails on that table, which is the failure to fix by running the job, not by editing the dump. The
restore runs with `ON_ERROR_STOP`, so a restore onto a database without pgvector stops at that table.
Restore on the pgvector image, or take the table out of the dump first.

The blocks below use `${DB_APP_USER:-barako_app}` and `${DB_USER:-postgres}`, which the shell reads,
not `.env`. Export them first (`export DB_APP_USER=...`) if you changed them, or read them from `.env`
the way `scripts/restore-db.sh` does.

Run ad hoc SQL against the restored database as the app role too, never as the owner. The
development stack has no owner job and no app role, so its block restores as the owner;
`scripts/restore-db.sh` picks the right one for the stack it finds.

**docker compose, development stack**

```bash
F=./backups/barako_backup_2026-08-30_02-00-00.sql.gz
# Before pipefail: grep -q exits early and would make gunzip report a broken pipe.
gunzip -t "$F" && gunzip -c "$F" | head -c 4096 | grep -q "PostgreSQL database dump" || { echo "bad archive"; false; }
set -o pipefail
docker compose stop app
docker compose exec -T postgres psql -U postgres -d postgres -v ON_ERROR_STOP=1 \
  -c 'drop database if exists barako_cms with (force)' -c 'create database barako_cms owner postgres'
gunzip -c "$F" \
  | docker compose exec -T postgres psql -U postgres -d barako_cms -v ON_ERROR_STOP=1
docker compose start app
```

**docker compose, production stack**

Archives live in a named volume rather than a host directory, so read them from inside the backup
container:

```bash
F=/backups/barako_backup_2026-08-30_02-00-00.sql.gz

# List what is there.
docker compose -f docker-compose.prod.yml exec db-backup ls -1 /backups

# Check the archive before anything is stopped or dropped.
docker compose -f docker-compose.prod.yml exec -T db-backup sh -c \
  "gunzip -t $F && gunzip -c $F | head -c 4096 | grep -q 'PostgreSQL database dump'" || { echo "bad archive"; false; }

set -o pipefail
docker compose -f docker-compose.prod.yml stop app

# Drop and recreate the database, owned by the owner role.
docker compose -f docker-compose.prod.yml exec -T postgres sh -c \
  'psql -U "$POSTGRES_USER" -d postgres -v ON_ERROR_STOP=1 \
     -c "drop database if exists ${POSTGRES_DB} with (force)" \
     -c "create database ${POSTGRES_DB} owner ${POSTGRES_USER}"'

# The owner job creates the app role and the extensions. Only this job, not the API.
docker compose -f docker-compose.prod.yml run --rm --no-deps postgres-extensions

# Restore as the app role. The awk drops CREATE EXTENSION and COMMENT ON EXTENSION lines, and the
# lines about schema extensions, and leaves the data blocks alone.
docker compose -f docker-compose.prod.yml exec -T db-backup sh -c "gunzip -c $F" \
  | awk 'c { print; if ($0 == "\\.") c = 0; next } /^COPY .* FROM stdin;$/ { c = 1 } /^(CREATE|COMMENT ON) EXTENSION / { next } /^(CREATE SCHEMA|ALTER SCHEMA|COMMENT ON SCHEMA) extensions[ ;]/ { next } /^(GRANT|REVOKE) .* ON SCHEMA extensions[ ;]/ { next } { print }' \
  | docker compose -f docker-compose.prod.yml exec -T -e PGOPTIONS="-c role=${DB_APP_USER:-barako_app}" postgres \
      psql -U "${DB_USER:-postgres}" -d "${DB_NAME:-barako_cms}" -v ON_ERROR_STOP=1

# Not `start app`. Up starts the API, which waits for the job and connects as the app role.
docker compose -f docker-compose.prod.yml up -d
```

**quickstart stack**

The service is `api`, not `app`, and the database defaults to `barakocms` rather than `barako_cms`:

```bash
cd quickstart
F=/backups/barako_backup_2026-08-30_02-00-00.sql.gz

# Check the archive before anything is stopped or dropped.
docker compose exec -T db-backup sh -c \
  "gunzip -t $F && gunzip -c $F | head -c 4096 | grep -q 'PostgreSQL database dump'" || { echo "bad archive"; false; }

set -o pipefail
docker compose stop api

docker compose exec -T postgres sh -c \
  'psql -U "$POSTGRES_USER" -d postgres -v ON_ERROR_STOP=1 \
     -c "drop database if exists ${POSTGRES_DB} with (force)" \
     -c "create database ${POSTGRES_DB} owner ${POSTGRES_USER}"'

docker compose run --rm --no-deps postgres-extensions

docker compose exec -T db-backup sh -c "gunzip -c $F" \
  | awk 'c { print; if ($0 == "\\.") c = 0; next } /^COPY .* FROM stdin;$/ { c = 1 } /^(CREATE|COMMENT ON) EXTENSION / { next } /^(CREATE SCHEMA|ALTER SCHEMA|COMMENT ON SCHEMA) extensions[ ;]/ { next } /^(GRANT|REVOKE) .* ON SCHEMA extensions[ ;]/ { next } { print }' \
  | docker compose exec -T -e PGOPTIONS="-c role=${DB_APP_USER:-barako_app}" postgres \
      psql -U "${DB_USER:-postgres}" -d "${DB_NAME:-barakocms}" -v ON_ERROR_STOP=1

# Not `start api`. Up starts the API, which waits for the job and connects as the app role.
docker compose up -d
```

**Kubernetes**

```bash
kubectl -n barako-cms scale deployment/barako-cms --replicas=0

kubectl -n barako-cms run restore --rm -it --restart=Never \
  --image=postgres:16-alpine \
  --overrides='{"spec":{"volumes":[{"name":"b","persistentVolumeClaim":{"claimName":"barako-backups"}}],
                "containers":[{"name":"restore","image":"postgres:16-alpine","stdin":true,"tty":true,
                "volumeMounts":[{"name":"b","mountPath":"/backups"}]}]}}' \
  -- sh -c 'gunzip -c /backups/$(ls -1 /backups | tail -1) \
      | PGPASSWORD=$PGPASSWORD psql -h postgres-service -U postgres -d barako_cms -v ON_ERROR_STOP=1'

kubectl -n barako-cms scale deployment/barako-cms --replicas=2
```

`ON_ERROR_STOP=1` is not optional. Without it `psql` reports success after skipping every statement
it could not apply, which is the same failure shape as the empty gzip.

## Restoring into a database that is not empty

Do not. Restoring over an existing schema can appear to work because the objects the dump failed to
carry are already there, so you learn nothing about whether the archive is complete.

Drop and recreate first:

```sql
drop database barako_cms with (force);
create database barako_cms;
```

The CI drill does exactly this, and asserts the database has zero tables before restoring, so a
restore that quietly relies on leftovers fails there rather than in front of a customer.

## After a restore

Check three things, in this order:

1. **The app boots.** It applies the Marten schema at startup under `CreateOnly`, so a restore that
   lost an object fails loudly here rather than later. If it exits non-zero, read the error: it
   names the object.
2. **You can sign in.** Proves the users, roles and password hashes came back.
3. **Content is served.** `GET /api/contents` should report the row count you expect.

The projection daemon resumes from `mt_event_progression`, which the dump carries, so workflows do
not re-fire for events that were already processed. If that table were lost, the first boot would
replay every event and send every email again, which is why the drill checks the app rather than
just the row counts.

## What is not covered

- **Point-in-time recovery.** These are nightly snapshots. Losing up to a day of writes is the
  stated exposure, and closing it means WAL archiving, which is a Postgres decision rather than a
  barakoCMS one.
- **Files.** The Files module stores bytes in Postgres by default, so they are inside the dump. With
  the S3 module configured they are not, and that bucket needs its own backup.
- **An RPO or RTO.** There is no measured recovery time to quote in a contract. The CI drill gives a
  lower bound on a small database and nothing more.
