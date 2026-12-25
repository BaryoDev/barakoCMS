# Migrations: the ledger and `db-migrate`

Production runs Marten with `AutoCreate.CreateOnly`: a missing table is created on start, an existing
one is never altered. A release that changes an existing object, or has to rewrite stored data,
ships a SQL file for it. Through 4.5.0 those files were applied by hand with `psql` and nothing
recorded which had run. From 4.6.0 the host keeps a ledger and has one command that applies what
the ledger lacks.

- The ledger is the table `public.barako_migrations`: one row per migration, with its owner
  (`core` or a module name), its id (`<version>/<file name>`), the SHA-256 of the file, a state and
  when it was recorded.
- Core and each module ship their files inside their own assembly. A module's files are considered
  only while that module is enabled.
- `db-migrate` is an argument to the image, like `db-assert`.
- A `db-migrate` or `db-assert` job needs the same `AllowedHosts` and `InitialAdmin` settings as the
  service, because the host checks run before the command starts.

## Running it

Stop the API first, then migrate, check, and start. With compose, from the directory holding your
compose file and `.env`. From 6.0, `postgres-extensions` (the app role job, which needs `DB_APP_PASSWORD`)
runs before `db-migrate` and must exit 0: the API connects as the app role, which does not exist on a
5.x volume, and a migration's DDL fails as a non-owner until the job has run. The quickstart file
has the same job, so the same order applies there, with `api` in place of `app`.

```bash
docker compose pull
docker compose stop app
docker compose run --rm postgres-extensions
docker compose run --rm --no-deps app db-migrate
docker compose run --rm --no-deps app db-assert
docker compose up -d
```

Without compose, stop the service, then pass the same connection string and JWT key the deploy
uses:

```bash
docker run --rm \
  -e ConnectionStrings__DefaultConnection="$CONNECTION_STRING" \
  -e JWT__Key="$JWT_KEY" \
  ghcr.io/baryodev/barako-cms:<version> db-migrate
```

Why stopped: a file takes locks on the tables it changes and waits behind every open transaction
on them, and an index built `CONCURRENTLY` waits for every transaction older than itself. A running
API keeps a transaction open for as long as it runs, so against a live API that build does not
finish, and the command sits there holding the migration lock. Before the first file it runs,
`db-migrate` counts the other sessions that have a transaction open on the database and prints

```
warning    1 other session(s) have a transaction open on this database. Stop the API before migrating: ...
```

It warns and carries on. It cannot tell an API from a backup job, so the decision stays yours.

If you cannot stop the service first, run `db-migrate --status` while it serves, which only reads.
If nothing is `pending`, running `db-migrate` records the rest without executing a file. Some files
say in their header that they can go in while the old build still serves: the three Marten event
store files (4.3.0, 4.4.0, 5.0.0) and `core/4.6.0/event-correlation-metadata`. When those are the only
pending files, `db-migrate` can run under the old build; it prints the warning above and goes on,
and each of them is safe to run again. Deploy soon after, since an old instance that restarts
fails its own start-up check. For any other pending file, take the downtime: there is no supported
way to run it under a serving API.

`db-migrate` applies the shipped SQL files, then creates the tables and other objects the build
declares that the database does not have at all. `db-assert` then checks that the schema is what the
build declares. They answer different questions, so run both.

| Command | What it does | Exit code |
|---|---|---|
| `db-migrate` | Runs every migration the ledger lacks, in order, then creates the missing tables and functions. | 0 when all of them are recorded and the schema objects are created, 1 when it stopped |
| `db-migrate --status` | Prints each migration and its state, and each missing table as `pending    create <name>`. Changes nothing and does not create the ledger table. | 0 when every shipped migration has a row, none is `changed` and no table is missing, otherwise 1 |
| `db-migrate --record <key>` | Writes the row for a file you applied by hand. Does not run it. | 0, or 1 for a key this build does not ship |
| `db-migrate --forget <key>` | Removes a row, after you rolled the file back by hand. | 0, or 1 for a key this build does not ship |

A key is `owner/version/name`, exactly as `--status` prints it, such as
`core/4.2.0/site-share-links` or `Files/4.2.0/stored-files-parent-index`. It is matched exactly,
case included.

A host built from the NuGet packages answers the command when its `Program.cs` ends with
`Environment.ExitCode = await app.RunBarakoCommandsAsync(args);`, as both hosts in this repository
do. That call also runs `db-assert`, `db-patch` and `db-apply`, and serves when no command is named.
A host that still ends with `app.RunJasperFxCommands(args)` has no `db-migrate`, though its start
log will name the command: change that line first. Its `db-assert` also does not report an extra column
or index on `mt_doc_contents`.

## What a run does

1. Takes a session advisory lock (key `8242026901`) on its own connection. If another `db-migrate`
   holds it, this one prints that, changes nothing and exits 1. It does not wait.
2. Creates the ledger table if it is not there, and reads it.
3. Stops, before running anything, if a migration that was run or recorded here has a different
   checksum than the file this build ships. See [A file that changed](#a-file-that-changed).
4. Goes through the shipped migrations in order: core's first, by version then file name, then each
   module's. A migration that has a row is left alone.
5. Runs each remaining file in a transaction together with its ledger row, and prints
   `applied    <key>`. A notice the file raises is printed as `notice     <key>  <text>`.
6. If the file has a skip query, asks it again after the file has run. It has to answer true now.
   If it does not, the file is failed and nothing is recorded.
7. Stops at the first file that fails, prints `failed     <key>` with the database's error, and
   exits 1.
8. When every file is recorded, takes the schema lock a starting API takes and creates what the
   loaded modules declare and the database lacks entirely: the table, its indexes and its functions,
   printed as `created    <name>`. This is what the API's `CreateOnly` start does for a new
   document type, done before the API starts so `db-assert` can pass.

Step 8 creates and nothing else. A table that exists is not read for change and not altered, so an
extra or missing index or a changed column on it is left as it is and `db-assert` still fails on it.
That is real drift: fix it with a migration file or `db-patch`. A new document type in a release
therefore no longer shows up as outstanding in `db-assert`.

An extra column or index on `mt_doc_contents` is the exception to the last part. `db-patch`,
`db-apply` and a start never drop one, so drop it by hand. `db-assert` names it and exits 1. The
`slug_key` column and its index belong there.

What commits together: a file and its row. If the file fails, or the process dies part way through
it, the transaction rolls back, there is no row, and the next run starts that file from the top.
Files before it stay applied and recorded.

One kind of file cannot run in a transaction: one that builds an index `CONCURRENTLY`. Such a file
says so with a `-- barako:no-transaction` line. It is executed first and recorded after, so a
process that dies between the two leaves the change without its row and the next run executes the
file again. A file marked that way has to hold one statement, and has to carry a skip query or a
`-- barako:rerunnable` line; the command refuses one that has neither.

### Stopping a run

There is no time limit on a file. An index build or a backfill takes as long as the table needs.

Ctrl+C, and the SIGTERM that `docker stop` sends, are caught. The command asks the server to
cancel the statement in flight, the file's transaction rolls back, the lock is released, and it
prints `cancelled  <key>` and exits 1. A `no-transaction` index build that is cancelled leaves an
invalid index behind; see the next section.

### A run that was killed

`kill -9`, a container removed without a stop, or a lost network connection give the command no
chance to cancel anything. The server already has the whole file and keeps executing it until the
statement ends or it next notices the client is gone. Until then that session holds its table locks
and the migration lock, and the next `db-migrate` prints

```
Another db-migrate run holds the migration lock on this database. Nothing was changed. ...
```

with no run alive. This finds the session:

```sql
select a.pid, a.state, a.xact_start, left(a.query, 80) as query
from pg_locks l
join pg_stat_activity a on a.pid = l.pid
where l.locktype = 'advisory'
  and (l.classid::bigint << 32) | l.objid::bigint = 8242026901
  and l.objsubid = 1;
```

Either wait for it, or end it with `select pg_cancel_backend(<pid>);` (the statement) or
`select pg_terminate_backend(<pid>);` (the session). A transactional file then rolls back and has
no row, and the next run starts it from the top.

### An index build that was interrupted

A `CONCURRENTLY` build that is cancelled or killed leaves the index in place and marked invalid.
`CREATE INDEX CONCURRENTLY IF NOT EXISTS` then skips, because the name exists. `db-migrate` does
not record that as done: the file's skip query, asked again after the file ran, still answers
false, so the run prints

```
failed     Files/4.2.0/stored-files-parent-index  the file ran and its skip-when query still answers false, ...
```

and exits 1. Find and drop the invalid index, then run `db-migrate` again:

```sql
select indexrelid::regclass from pg_index where not indisvalid;
drop index concurrently public.mt_doc_stored_files_idx_parent_file_id;
```

## A database that predates the ledger

Every deployment that started before 4.6.0 has applied files by hand and has no ledger. Some of
those files must not run a second time: `migrations/4.0.0/3.x-to-4.0.sql` rewrites content
statuses and replaces a function a later file replaces again, and several files end by turning row
level security off on a table, which would remove a tenant policy on a database with
`Tenancy:DatabaseEnforcement` on.

The rule the first run follows is the same rule every run follows, for any migration with no row:

- If the file carries a `-- barako:skip-when:` query and it answers true, the change is already in
  the database. The file is not run. It is recorded with state `baselined` and the run prints
  `baselined  <key>  (not run: its skip-when query found the change already in place)`.
- Otherwise the file is run and recorded with state `applied`. That includes a file with no skip
  query at all.

Every file released through 4.5.0 carries a skip query that looks for the object the file creates
(the table, the index, the column, or the function body). Two tests hold each of the ten on both
sides: `MigrationSkipQueryTests` builds a database that lacks the change and expects the query to
answer false, runs the file, and expects true; `MigrationHostTests` expects true on a current
schema. So on a database that is up to date with 4.5.0, the first `db-migrate` of 4.6.0 prints ten
`baselined` lines for a Suite host (seven for a core-only host), runs only the files 4.6.0 added,
and ends with a line such as `2 applied, 10 baselined, 0 already recorded.`

A file is never recorded as `applied` unless this command ran it. `baselined` always means "not run,
because the database did not need it", and it is always printed.

On a database that is behind, the same rule runs what is missing: a file whose skip query answers
false is run. By those queries a 4.1 database gets `core/4.0.0/3.x-to-4.0` baselined and the 4.2.0
and later files applied, and a 3.x database gets all of them applied, in order. CI does not run
`db-migrate` against a real 3.x or 4.1 database yet (see [Limits](#limits)), so on such a database
run `db-migrate --status` first and compare it with what you know was applied. Read
[upgrading-to-4.0.md](upgrading-to-4.0.md) too: the checks it lists before the 4.0.0 file still
apply, and the user file still refuses when two accounts differ only by case.

A file added from 4.6.0 on that has no skip query is run on a database with no ledger, whether or
not it was applied there by hand. Such a file has to say `-- barako:rerunnable`, and a test fails
if one has neither line. If you applied one by hand and would rather it did not run again, record
it first:

```bash
docker compose run --rm --no-deps app db-migrate --record core/4.6.0/<name>
```

Run `db-migrate --status` first if you want to see what the run would do. `pending` will run,
`not-needed` will be recorded as baselined without running.

## A new database

A database nothing has started against has no `mt_doc_users` table. No shipped migration applies
to it, because the first start creates every object in its current shape. A normal start,
`db-apply` and `db-migrate` each record every shipped migration as `baselined` on such a database
and run none. `db-migrate` then creates the schema, as a start would. A start and `db-apply` write those rows before they create the schema, so one that
dies in between leaves rows and no tables, and the next start creates the tables.

Without this, the first `db-migrate` on an install that began on a release with the ledger would
run every file that has no skip query against a schema that was already current.

## A file that changed

A released migration file is never edited, comments included. A further change ships as a new
file. In this repository a test holds that: `ShippedMigrationTests.A_released_migration_file_has_not_been_edited`
pins the checksum of every file in a released version, so an edit fails in CI, not at a deploy.

The ledger enforces it at the database too. When a row's checksum differs from the file this
build ships, what happens depends on the row's state:

- `applied` or `recorded`: the file's content is what this database is taken to have. `db-migrate`
  prints

  ```
  changed    core/4.6.0/<name>  recorded <checksum>, this build ships <checksum>
  ```

  runs nothing at all, and exits 1. `--status` prints the same line and exits 1.
- `baselined`: the file never ran on this database and never will, so the edit cannot have split
  what ran from what is recorded. `db-migrate` prints a `warning` line with both checksums and
  carries on, and `--status` marks the line and still exits 0. The warning repeats on every run
  until you accept the file with `--record`.

Line endings are not part of the checksum, so a CRLF checkout builds the same file. Everything
else is.

If the file this build ships is right and the database already has its change, record it again
with `db-migrate --record <key>`. That replaces the checksum and sets the state to `recorded`.

## Rolling back

`db-migrate` never runs a rollback file. Each migration still has its `rollback-*.sql` beside it
under `migrations/<version>/`, applied by hand, newest first, as
[upgrading-to-4.0.md](upgrading-to-4.0.md) describes.

After rolling a file back, remove its row, with the image you are rolling back from:

```bash
docker compose run --rm --no-deps app db-migrate --forget core/4.6.0/<name>
```

A row left behind says the file is applied, so the next upgrade would skip it and `db-assert` or
the start would then report the missing object. The ledger table itself can stay: an older
release does not declare it and ignores it.

A rollback is not always only a drop. `migrations/6.0.0/rollback-workflow-run-parked-key-index.sql`
cancels the runs that are waiting on a `Wait` step before it drops the index, because a release
without the step does not know the `Parked` status and would leave them stuck. Read its header for
what is lost, and apply it with the API stopped.

`migrations/6.0.0/workflow-run-used-callback-key-index.sql` adds the index a repeat of a workflow
callback is found by, and its rollback only drops it. A release without the callback step runs a
`Request`, `Webhook` or `Publish` step that names `ResumeOn` as a plain one, so take `ResumeOn` out of such workflows
before the older build starts. A build without the `Publish` callback sends a parked `Publish` message with the
stand-in text where the address goes and marks it delivered, so drain the parked `Publish` runs, or wait them out,
before rolling back. The runs waiting on a callback are ended by the parked-key rollback
above.

`migrations/6.0.0/action-link-use-content-id-index.sql` adds the index the `ActionLink` wait reads confirmed links by, and its
rollback only drops it. Without the file an upgraded database still answers, and each read scans the tenant's marks. It is
built with `CONCURRENTLY`, so run it with the API stopped like every upgrade file.

`migrations/6.0.0/content-missing-search-text-index.sql` adds the index the start reads to find entries with no search
text, and its rollback only drops it. A new database gets it with its content table. An upgraded database without the
file keeps the slow check: each start reads every entry of the default tenant, and on a large site that can pass the
command timeout and fail the seed, which leaves `/health/ready` unhealthy. `db-assert` does not report the missing index,
so check `db-migrate --status`.

`migrations/6.0.0/content-schedule-index.sql` adds the index the scheduled publishing check reads to find entries with a
publish, unpublish or sensitivity time, and its rollback only drops it. A new database gets it with its content table. An
upgraded database without the file works as before and reads every entry of a tenant on each check, once a minute.
`db-assert` does not report the missing index, so check `db-migrate --status`.

`migrations/6.0.0/content-slug-key.sql` adds the `slug_key` column to the content table, and the index that a read by slug
and the slug check on create use. `migrations/6.0.0/content-list-columns.sql` adds the four `list_` columns and the index
`mt_doc_contents_idx_list` that a plain public list (no filter, sort, near or `changedSince`) is read and counted from. It
adds the slug key too when it is missing, so an upgrade from 5.x rewrites the table once: `db-migrate` runs it first and
records `content-slug-key` as already done. By hand, apply `content-list-columns.sql` before the slug file, or the table
is rewritten twice. `content-list-vacuum.sql` then runs `VACUUM (ANALYZE)` on the content table, outside a transaction, so
the count of a list can be answered from the index.

`migrations/6.0.0/content-list-counts.sql` adds `barako_list_counts`, the total of each plain public list: published
Public and Members entries counted for each tenant, type and sensitivity. Triggers on the content table keep it in the
transaction of each write, so a change is in the total on the next read. The file locks out writes of contents while it
counts every entry once. With the tenant wall on it also lifts row security for that count and puts it back before it
commits, which holds reads of contents until then. Run it after `content-list-columns.sql`, as the owner of the content
table (`db-migrate` as the app role is). A role that cannot see every tenant's entries stops with an error and nothing
changes. A new database gets the same objects with its content table. Without the file an upgraded database still
answers, and each total is counted from the list index as before.

The totals follow every write that fires triggers, `TRUNCATE` and `COPY` included. Only those triggers and the rebuild
write them: a row that a statement sent to `barako_list_counts` itself inserts or updates is skipped, so a data-only
restore of both tables adds up without `--disable-triggers`. The totals do not follow entries written with triggers off:
`session_replication_role = replica`, logical replication into this database, a data-only restore of the content table
alone with `--disable-triggers`, or a trigger someone disabled. Nor do they follow rows deleted from
`barako_list_counts` by hand. After any of those, count again as the owner of the content table, then restart the API.
Writes of entries wait while it runs, and with the tenant wall on reads wait too:

```sql
select public.barako_list_counts_rebuild();
```

The API checks the table, the four triggers on the content table and the guard on the totals table
(`barako_list_counts_guard`) when `ApplyMartenSchemaAsync` runs, and counts as before when one is missing or disabled.
It does not check again while it runs: a trigger disabled after the start leaves totals behind until the rebuild, a
guard disabled after the start lets a restore or a write by hand change a total, and a table dropped after the start
fails every plain public list until the API restarts. The role the API connects as needs `select`, `insert`, `update`,
`delete` and `truncate` on `barako_list_counts`, or every write of an entry fails. A migration of your own that lifts
`FORCE ROW LEVEL SECURITY` on the content table to change the type, status or sensitivity of entries across tenants has
to lift it on `barako_list_counts` too, and force it again, or its write is refused by the policy of the totals table.

Adding the columns rewrites the table and holds an exclusive lock until it is done, so stop the API first, leave free
disk for a second copy of the table, and expect the time to grow with the number of entries. Without the files an
upgraded database still answers, and each of those reads scans the type. The API decides which query to send when
`ApplyMartenSchemaAsync` runs, so restart it after applying them. A host of your own whose `Program.cs` does not call
`ApplyMartenSchemaAsync` keeps the old queries, with or without the files.

`rollback-content-list-counts.sql` drops the totals table, its triggers and functions; alone it turns a public list
back to counting. `rollback-content-slug-key.sql` drops the slug index, its column and two functions, and
`rollback-content-list-columns.sql` drops the list index, the four columns, their function and the totals triggers, which
read those columns, along with the [fast search](#fast-search-tables) objects. Run all three, in that order, before starting an older image, which refuses to start while any of the
columns is there. Then remove the rows from the 6.0 image with `db-migrate --forget` for
`core/6.0.0/content-list-columns`, `core/6.0.0/content-list-counts`, `core/6.0.0/content-list-vacuum` and
`core/6.0.0/content-slug-key`.

Upgrade every node before a workflow with a `Wait` step is saved. A node from a release without the
step cannot run one: the step fails with "No handler is registered for action type 'Wait'", and a
run parked by a newer node is not resumed by it.

## Fast search tables

Fast public search is off until an operator runs the `search-signatures` command. No migration file creates its
objects, `db-migrate` does not, and a new database starts without them. This release installs and fills the tables.
Search does not read them yet, so answers are the same with or without them.

An API started after a run signs each entry as it saves it, in the same transaction. It looks for the tables when
`ApplyMartenSchemaAsync` runs at start, so restart it after the first run. An entry saved by a process that has not
made that check waits unsigned for the next run. So does an entry that code saves for a tenant other than its
session's (`ForTenant`). Run the command again after the restart to sign what was saved in between.

```bash
docker compose run --rm --no-deps app search-signatures
```

Run it after `db-migrate`, as the owner of the content table (`db-migrate` as the app role is) or a superuser. It
refuses when the columns of `content-list-columns.sql` are missing, and when another run holds the database. It does
this:

1. Installs `barako_search_sigs` (one row per entry, with a signature of 8192 bits), `barako_search_state`, four
   triggers on the content table and their functions. This is one transaction that locks out writes of contents while
   it adds a row for every entry. Reads of contents wait too, until it commits, in two cases: the tenant wall is on (it
   lifts row security for the rows and puts it back), or some of the triggers are already there, as after one was
   disabled or a table dropped (it drops and creates them). On a first install with the wall off, reads go on. When
   everything is already there, it takes no such lock.
   The install waits for running transactions that have written contents to end, and when reads wait for it, for those
   that have read them too. While it waits, new writes (and in those two cases new reads) queue behind it. The command
   puts no time limit on that wait, so run it when no long transaction is open.
2. Signs every row that has no signature or an old one, one row per transaction. Stop it at any point and run it again:
   it carries on with what is left.
3. Records that the fill finished, runs `VACUUM (ANALYZE)` on the signature table, and prints the entries, unsigned
   rows and stale rows of each tenant.

`search-signatures --status` prints which objects are there and the same counts, and changes nothing. Exit code 0 means
ready, or for `--status` that it was read.

With the tenant wall on, the tenants come from the tenant registry and the default tenant. Rows written under a tenant
that is not registered stay unsigned.

The triggers keep a row for every entry through each write, `TRUNCATE` and `COPY` included, and fire in the replica
role too. They do not follow entries written by logical replication into this database, by a restore with
`--disable-triggers`, or while someone disabled a trigger, nor rows deleted from `barako_search_sigs` by hand.

A trigger counts only when it is enabled `ALWAYS`. A restore with `--disable-triggers` leaves the triggers enabled
without it, so after one the API's check and `--status` report them, and a plain run installs them again, adds the
missing rows and signs again the entries whose text changed. A disabled trigger is handled the same way.

In the other cases the triggers look right, and a plain run does not compare the rows with the entries, because that
reads every entry. That covers logical replication, rows deleted by hand, and a trigger that was off and was put back
with `ENABLE ALWAYS`. `--status` still says ready. After any of those, run this as the owner of the content table.
Writes of entries wait while the rows are compared, and with the tenant wall on reads wait too. It puts no time limit
on its own wait for running transactions either. When an object is missing it installs first, and step 1 says when that
holds reads:

```bash
docker compose run --rm --no-deps app search-signatures --repair
```

For a data only restore, leave out the data of both tables (`--exclude-table-data` for `barako_search_sigs` and
`barako_search_state`), then run the command on the restored database.

The role the API connects as needs `select`, `insert`, `update`, `delete` and `truncate` on `barako_search_sigs`, or
every write of an entry fails, and `select` on `barako_search_state`. When that role owns the content table, as
`db-migrate` leaves it, it has them. The API checks the objects when `ApplyMartenSchemaAsync` runs and logs a warning
when they are there but cannot be used. A migration of your own that lifts `FORCE ROW LEVEL SECURITY` on the content
table to change entries across tenants has to lift it on `barako_search_sigs` too, and force it again, or its write is
refused by the policy of the signature table.

To remove all of it, stop the API and run `rollback-content-search.sql`, then start it again. Stop it first: if the
file runs while an API that found the tables at start is up, every save that creates or changes an entry fails until
that API is restarted. `rollback-content-list-columns.sql` drops these tables too, with the same effect. The entries
are not touched:

```bash
psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-content-search.sql
```

## The slug key after a collation library upgrade

`slug_key` holds the first 200 characters of the content type and of the slug, lower cased by Postgres when the entry
was written. An upgrade of the collation library (a new base image under the same data volume, for one) can change what
`lower()` answers for some characters. An entry whose stored key no longer matches is then not found by its slug until
its row is written again, and the uniqueness check can accept a second entry with that slug. To recompute every key, stop the API and run this as the app role:

```sql
DO $refresh$
DECLARE
    walled boolean;
    searched boolean;
BEGIN
    LOCK TABLE public.mt_doc_contents IN ACCESS EXCLUSIVE MODE;
    SELECT c.relforcerowsecurity INTO walled FROM pg_class c WHERE c.oid = 'public.mt_doc_contents'::regclass;
    IF walled THEN
        ALTER TABLE public.mt_doc_contents NO FORCE ROW LEVEL SECURITY;
    END IF;
    -- The fast search table, when the database has it: the update fires its trigger.
    SELECT c.relforcerowsecurity INTO searched FROM pg_class c WHERE c.oid = to_regclass('public.barako_search_sigs');
    IF searched THEN
        ALTER TABLE public.barako_search_sigs NO FORCE ROW LEVEL SECURITY;
    END IF;
    UPDATE public.mt_doc_contents SET data = data;
    IF walled THEN
        ALTER TABLE public.mt_doc_contents FORCE ROW LEVEL SECURITY;
    END IF;
    IF searched THEN
        ALTER TABLE public.barako_search_sigs FORCE ROW LEVEL SECURITY;
    END IF;
END
$refresh$;
```

The `ALTER TABLE` lines are needed with [the tenant wall](tenancy-at-the-database.md): without them the statement
runs outside any tenant, updates no rows and reports no error. The update writes a new copy of every row, so leave the
free disk the file that added the column needed. A dump and restore computes the keys again by itself.

## Applying a file by hand

The files stay readable under `migrations/<version>/`, each with the `psql` command in its header.
Applying one by hand still works. Follow it with `db-migrate --record <key>`, or for a file
that has a skip query just run `db-migrate`, which finds the change in place and baselines it.

## With tenancy enforced at the database

With `Tenancy:DatabaseEnforcement` on, the app connects as a role that is not a superuser, and
`db-migrate` connects as the app does.

- A file that says it needs a superuser (it refuses with an error otherwise) is applied by hand as
  that superuser and then recorded with `--record` as the app role. Run it with
  `PGOPTIONS='-c search_path=pg_catalog,pg_temp'`, so it uses only built in functions and operators.
  [Deploy in production](deploy-in-production.md#database-roles) lists those files. `db-migrate`
  does load them like any other file, so run as the app role it stops at the file's own refusal:
  it prints `failed` with that error, keeps the rows of the files before it and leaves none for the
  failed one. Apply the file by hand as described, record it, and run `db-migrate` again.
  Do not run `db-migrate` itself as a different role than the app: the ledger table
  would be created owned by that role and the app could not read it.
- From 6.0 no new migration needs a superuser or a role that bypasses row level security. A
  migration that must reach every tenant's rows runs as the app role, which owns the tables, and
  lifts `FORCE ROW LEVEL SECURITY` inside its own transaction:

  ```sql
  ALTER TABLE public.mt_doc_example NO FORCE ROW LEVEL SECURITY;
  -- the statements that need every tenant's rows
  ALTER TABLE public.mt_doc_example FORCE ROW LEVEL SECURITY;
  ```

  A failed transaction rolls the first statement back, so the table is never left unforced. A test
  fails a new file under `migrations/` that mentions `rolsuper` or `rolbypassrls`.
- A file that creates a table creates it without the tenant policy, because the policy is
  something the app adds when it creates the table itself. That applies to
  `Forms/4.2.0/forms-public-forms`, `Forms/4.6.0/forms-email-verification`,
  `core/4.3.0/collection-syncs` and `core/4.2.0/site-share-links` when their table is missing. `db-assert` then reports the policy as outstanding. Add it with
  `db-apply`, then run `db-assert` again:

  ```bash
  docker compose run --rm --no-deps app db-migrate
  docker compose run --rm --no-deps app db-apply
  docker compose run --rm --no-deps app db-assert
  ```

  This is the same gap the hand route had, written up in the header of
  `migrations/4.2.0/site-share-links.sql`. [tenancy-at-the-database.md](tenancy-at-the-database.md)
  has the queries that show the policy is there.
- `core/4.7.0/tenant-policy-restore` puts that policy back on core's tables among them
  (`mt_doc_site_share_links`, `mt_doc_collection_syncs`) and on
  `mt_doc_content_type_sourcing_policies`, wherever one lacks it and another table in `public`
  carries it, copying the policy from that table. It covers a table one of those files created
  before the app added the policy, and one a hand run of a file took it off again. With no table
  carrying the policy, which is enforcement off, it changes nothing.
- `Forms/4.7.0/forms-tenant-policy-restore` does the same for the Forms tables
  (`mt_doc_public_forms`, `mt_doc_form_email_verifications`, `mt_doc_form_email_budgets`). It ships
  from Forms, so it runs after the Forms files that create those tables, including on a database
  where Forms is turned on later.

## What a start does with the ledger

A normal start never runs a migration. It reads the ledger, and when a shipped migration has no
matching row it logs one warning naming the pending ids, the ones that will be baselined and the
ones whose checksum changed. If the ledger cannot be read the start logs that and carries on.

When the module schema preflight refuses a module (see MODULES.md), the refusal names that
module's pending migration ids and `db-migrate`.

## Modules

A module ships its migrations in its own assembly, as embedded resources named
`barako-migrations/<version>/<name>.sql`. The ledger records them under the module's `Name`.
MODULES.md has the project file lines.

- A module that is not enabled contributes no files. Its existing rows stay, and `--status` lists
  them as `not-loaded`.
- Core's files run before any module's. One module's files do not run in any promised order
  relative to another module's.
- Enabling a module on a database that has never had it: its tables do not exist, so a file that
  alters one of them needs a skip query that is also true when the table is missing (the first
  start creates the table current). `Files/4.2.0/stored-files-parent-index` is the example.

A file under `migrations/` belongs to a module when that module's project embeds it, and ships
from that module. `scripts/upgrade-check.sh --list` prints those files under their own heading.
Every other file under `migrations/<version>/` ships from core, including files added later, with
no list to update. `scripts/check-module-versions.sh` counts a change to a file a module links
from `migrations/` as a change to that module, so the module's version has to move with it.

## Writing a migration file

- Put it at `migrations/<major.minor.patch>/<name>.sql`. Letters, digits, dots, dashes and
  underscores in the name. The build picks it up.
- Put its rollback beside it as `rollback-<name>.sql`. A file whose name starts with `rollback-` is
  never shipped as a migration. Any other name is.
- Plain SQL only: no `psql` meta-commands, and no `BEGIN` or `COMMIT`, since the command supplies
  the transaction.
- Say what happens where the change is already in place. Either add one line with a query
  returning one boolean, true when the database does not need the file:
  `-- barako:skip-when: select to_regclass('public.mt_doc_things') is not null`,
  or, if running the file a second time changes nothing, add `-- barako:rerunnable`. A file from
  4.6.0 on with neither fails `ShippedMigrationTests`. The skip query runs in a read-only
  transaction before the file, and is asked again after it: the file has to make it true.
- If it cannot run in a transaction, add `-- barako:no-transaction` and keep it to one statement.
- A line starting `-- barako:` that is not one of those three stops the command, so a misspelt
  directive is not read as a comment.
- Once the version it is in has been released, do not edit it, not even a comment. Pin its
  checksum in `ShippedMigrationTests.Released` in the release commit; the test names the line to add.

## Partitioning the webhook delivery table

The webhook delivery table, `mt_doc_webhook_deliveries`, can be a table partitioned by day, one
partition for each day a delivery was made. It is off. A host that does not set
`Webhooks:Partitioning:Enabled` declares the table as it always has, and start makes no change to it.
A new database gets the partitioned table from its first start when the setting is on. An existing
database is moved by a command you run, never by a start.

What the setting does today: the table is split by `created_at`, the API makes the day partitions from
yesterday to seven days ahead at start and every hour, and a delivery for a day with no partition lands
in the `mt_doc_webhook_deliveries_default` partition Marten keeps, where it is still read and listed.
Retention drops whole partitions that are past it. See [Retention on the partitioned table](#retention-on-the-partitioned-table).

PostgreSQL 14 or later is needed. The command refuses an older server, and so does a start with the
setting on. The window is one day and is not a setting.

### Moving an existing database

`db-partition webhook-deliveries` copies the table into a partitioned one built from the declaration
Marten writes for this build, then swaps the two. It needs the same `AllowedHosts` and `InitialAdmin`
settings as `db-migrate`, and `Webhooks__Partitioning__Enabled=true`, because that setting is what makes
the build declare the partitioned table. Take a backup first.

1. While the API serves, with the setting on for the command only:

   ```bash
   docker compose run --rm --no-deps -e Webhooks__Partitioning__Enabled=true app db-partition webhook-deliveries --prepare
   ```

   This makes `mt_doc_webhook_deliveries_p622` and a partition for each day from the day before the
   oldest delivery to a week ahead (never more than 400 days behind the newest, older rows go to the
   DEFAULT partition). It then puts a trigger on the old table so that every insert, update and delete
   after that point reaches the copy too, and copies what was there, one tenant at a time in batches
   of 5000 rows with a pause between them. It can be stopped with Ctrl+C and run again: it carries on
   from the position it recorded for each tenant. `--status` says where it stands.

   The trigger keeps the copy current for as long as it exists, and the copy only has partitions up to
   a week ahead of the day you prepared. If the swap comes later than that, running the command again
   repairs the days that fell into the copy's DEFAULT partition: the rows of each such day leave
   DEFAULT, the day gets its partition and the rows go back, in one transaction. It refuses, and says
   to run again, only for a day that still cannot be made.

2. Stop the API, then run the same command without `--prepare`, and start the API with the setting on:

   ```bash
   docker compose stop app
   docker compose run --rm --no-deps -e Webhooks__Partitioning__Enabled=true app db-partition webhook-deliveries
   docker compose run --rm --no-deps -e Webhooks__Partitioning__Enabled=true app db-assert
   ```

   The swap is one transaction. It takes an exclusive lock on the old table (waiting at most five
   seconds and trying up to six times), applies the deletes the trigger noted, counts the rows in both
   tables and stops if the counts differ, renames the old table to `mt_doc_webhook_deliveries_pre622`,
   gives the copy the names Marten declares, and drops the trigger. A failure rolls all of it back and
   the command can be run again. With `Tenancy:DatabaseEnforcement` on, the table and each of its
   partitions carry the `marten_tenant_isolation` policy afterwards, and each is forced, as the table is,
   so a statement that names a partition is filtered by tenant too.

A second run on a moved database prints `already` and changes nothing. The command refuses, and says
why, when the server is older than PostgreSQL 14, when the setting is off, when
`mt_doc_webhook_deliveries_pre622` already exists next to an unpartitioned table, when the old table
has a column the command does not know, and when a copy is there that this command did not make.

Do not run `db-apply` or `db-patch` with the setting on before the move. Under the settings this
repository ships (`CreateOnly`) both stop and change nothing, and so does a start, which says to run
this command. A host built to create and update everything (`AutoCreate.All`) would drop the table and
lose its rows, because Weasel plans a rebuild for a table that has to change shape.

With the tenant filter enforced by the database the command visits the tenants the registry lists,
erased ones included, and the default tenant. If the table holds rows of a tenant the registry does not
list, the row counts differ at the swap and it stops without changing anything.

What it costs: the table and its indexes exist twice until you drop the kept table, the copy writes
every row again (to the WAL, and so to replicas), and each delivery written while the trigger exists is
written twice. Time it with `--prepare` on a restored backup before the real run. The write stall at the swap
is the time to count both tables.

The copy is a new table. Grants, comments and views on `mt_doc_webhook_deliveries` stay with the kept
table, and a view over it keeps reading that frozen table, so repeat them on the new one if you have any.
The move runs as the table's owner, and the new table has the same owner.

### What is kept, and going back

The old table stays as `mt_doc_webhook_deliveries_pre622` for one release. It is no longer written to
after the swap. Drop it once you are sure of the move:

```sql
DROP TABLE public.mt_doc_webhook_deliveries_pre622;
```

While it exists the kept table is outside retention and the response body clear, which work on the
live table, so the response bodies and the expired rows in it stay until it is dropped. A tenant erase
does reach it: it deletes that tenant's rows from the kept table too, for as long as the table exists. A tenant export leaves it out, as it leaves out the webhook deliveries themselves.
If your deliveries hold bodies you must not keep, drop the kept table as soon as `db-assert` is clean
and the API is healthy.

To go back before the swap, run `db-partition webhook-deliveries --abort`: it removes the trigger, the
copy and the bookkeeping tables, and does not touch the old table.

To go back after the swap, stop the API, turn the setting off, and apply
`migrations/6.0.0/rollback-webhook-deliveries-partition.sql` with `psql`, as the database owner, as its header says. While the
kept table exists it is made equal to the partitioned one (rows written since are added, rows deleted
since are removed), the partitioned table is dropped and the kept table takes its name back. Once the
kept table is dropped the file builds a new table and copies every row, which takes as long as the move
did. Either way the `created_at` column is lost. If `Tenancy:DatabaseEnforcement` was turned on after
the move, the restored table gets the partitioned table's policy and is forced, whichever way it was
made. Nothing runs this file for you.

### Retention on the partitioned table

With the setting on, the hourly delivery sweep (the one that already runs under the advisory lock, on
one node at a time) first drops the day partitions that are past retention, then deletes rows as it
always did for whatever a drop cannot reach. Nothing new is scheduled and nothing is added to
configuration: `Webhooks:DeliveryLogRetentionDays` is still the window.

A partition is dropped only when all of these hold:

- Its day has ended at or before `now` minus the longest window of any tenant the sweep visits. A
  delivery in a dropped partition is therefore older than its window, and one in the partition that
  ends after the cutoff stays until that day ends: a delivery is kept at least its window and, in a
  complete pass, up to one day longer, never shorter. The sweep runs hourly, so add up to an hour. With
  7 days at 12:00 on the 10th, the partitions up to the 2nd go and the 3rd stays, with its rows from
  before the cutoff.
- No tenant keeps its rows forever. When one does (`Webhooks:DeliveryLogRetentionDays` 0 or less) nothing
  is dropped, and the row delete does what it always did, which for that tenant is nothing.
- Every tenant that has a row in it is past its own window at the end of that day. This is read before
  the detach, so a tenant the sweep was not told about, with a longer window, keeps the partition.
  With `Tenancy:DatabaseEnforcement` on, a partition cannot be read without naming a tenant, so this
  check is left out and the tenants the registry lists decide: rows of a tenant the registry does not
  list go with their partition once it is past the longest listed window.
- It is a day partition this code made: in the table's schema, named `mt_doc_webhook_deliveries_p` and
  eight digits, with bounds that are exactly that UTC day. Any other child of the table (a partition
  made by hand, one with wider bounds, one in another schema, a DEFAULT partition under another name)
  is never dropped, and the sweep logs that it exists. The DEFAULT partition Marten makes is never
  dropped either.
- Its day is before yesterday. The newest partitions are never dropped.

In multi tenant mode the row delete only visits the tenants the registry lists, and never the default
tenant. A drop removes every row in the partition. So rows under the default tenant, or under a slug
that is no longer registered, now go with their partition once it is past the longest window, which
the row delete on a table that is not partitioned leaves in place.

How it is dropped. There is one path. The detach and the drop run in one transaction, so they
happen together or not at all, and a failure rolls back and leaves the partition attached. The
transaction takes an `ACCESS EXCLUSIVE` lock on the delivery table for the drop. Each lock it takes
(the table, the partition and the DEFAULT partition) waits at most 2 seconds (`lock_timeout`), so the
waiting adds up to a few seconds, and each of its two statements runs at most 10 seconds
(`statement_timeout`). A pass takes the locks for at most 10 partitions. Readers and writers of the
table queue behind the lock while it waits and while it is held, which is normally milliseconds. The
tenants are read before the transaction starts, so a partition that is kept takes no lock on the
table. `DETACH PARTITION ... CONCURRENTLY` is not used: PostgreSQL refuses it on a table with a
DEFAULT partition, which Marten makes with the table and the sweep keeps. If a timeout is hit, the
pass ends with a warning and the next pass tries again.

A drop that passes the statement timeout is rolled back and logged, and it is tried again on the next
pass. The partitions after it wait behind it, and the rows are still deleted by row meanwhile.

A detach another session left pending (a `CONCURRENTLY` detach cancelled by hand) is not finished by
the sweep. The pass does not touch it, counts it as a child it cannot read, so the pass is not
complete, and the log names it. PostgreSQL answers 55000 (`object_not_in_prerequisite_state`) to a
detach of another partition of the same table while one is pending. The sweep stops the pass on that
answer, logs it, and deletes rows by row for every tenant until the pending detach is finished or
cancelled by hand.

How much a pass drops. At most 10 partitions, oldest first. The partitions left over are logged as
waiting. A pass is complete only when it dropped every partition that was past the cutoff and it could
read every child of the table. It is counted, not flagged: the partitions due minus the partitions
dropped is zero and no child is unknown. Any early stop (a timeout, the limit reached, a partition
kept for a tenant still inside its window, an error, the node losing the lock, a child the sweep does
not recognise) leaves the dropped count short, so the pass is not complete. Then the sweep deletes
rows by row for every tenant, in the partitions still there, so rows past retention do not wait for a
drop that did not happen. A complete pass deletes by row only in the DEFAULT partition, and for
tenants with a window shorter than the longest. The one exception is the day that ends after the
cutoff, which is kept by design.

What the sweep reports. `Webhook delivery retention removed N row(s)` counts rows deleted by row.
Rows that leave with a partition are not in it: counting them needs a scan of the partition and, with
the tenant filter enforced, a read that names a tenant. A drop is logged as
`Webhook delivery retention dropped N partition(s): <names>`, also when the pass then failed, and the
sweep's result carries the same count as `WindowsDropped`.

What it costs. A drop frees the partition's disk at once and does not delete the rows one by one, where
a row delete removes every row and leaves dead tuples for autovacuum. The price is the detach: the lock
above, and the rule that a delivery can be kept up to one day past its window. A host that needs the
exact window should leave partitioning off. The kept table `mt_doc_webhook_deliveries_pre622` is not
part of any of this.

### Rows in the DEFAULT partition

PostgreSQL refuses to make a day partition for a day the DEFAULT partition already holds rows for. The
API logs a warning naming the day when that happens and again while the DEFAULT partition holds rows
(by the statistics collector's count, which lags). The rows are still read. Move them out by hand: this
release has no step that does it.

Making a day partition scans the DEFAULT partition, with the table locked, to prove it holds no row for
that day. With millions of rows in DEFAULT that stalls writes for seconds, once a day. It applies to a
host that keeps deliveries forever (`Webhooks:DeliveryLogRetentionDays` 0 or less) or moved a table
with more than 400 days of history. A start or an hourly pass that cannot get the lock in two seconds
skips the day, logs a warning and tries again an hour later: start does not fail for it, and the rows
go to DEFAULT meanwhile.

## Limits

- The ledger lives in the `public` schema, where the shipped files also name their tables. On a
  host that moves Marten to another schema, `db-migrate` prints that it cannot tell what the
  database has had, records nothing and exits 1, and a start leaves the ledger alone.
- One database. Tenants are conjoined in one set of tables here, so a migration covers every
  tenant in one run; there is nothing per tenant to apply.
- `scripts/upgrade-check.sh` still applies the files with `psql`. It does not yet run `db-migrate`
  against a 3.x database.
- A host that mixes package versions, such as core 4.6.0 with a Files package older than the one
  that ships its migration, gets no Files migration from either.
- A connection pooler in transaction mode does not keep a session advisory lock on one server
  session. Point `db-migrate` at the database directly.
