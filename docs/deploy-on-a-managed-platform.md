# Deploying barakoCMS on a managed platform

barakoCMS is one container and one PostgreSQL database. Any platform that runs a container and
offers managed Postgres can host it: Azure App Service with Azure Database for PostgreSQL, AWS
Fargate with RDS, or Google Cloud Run with Cloud SQL. You do not manage a server on this path.

BaryoVM is not used here, and neither is `docker-compose.prod.yml`. The platform's own pipeline pulls
the image and runs it. The VM procedure is [deploy-in-production.md](deploy-in-production.md).

Every claim below about the image and the application comes from this repository's code or from
running the published `4.1.0` image. Claims about a platform's own behaviour are marked
**(platform docs, not tested here)**: check them against your provider before relying on them.

## The container

| | |
| --- | --- |
| Image | `ghcr.io/baryodev/barako-cms:<version>` |
| Pull | Anonymous. No registry credentials needed. |
| Architectures | `linux/amd64` and `linux/arm64` (checked on `4.1.0` and `latest`) |
| Port | `8080`, plain HTTP. The image sets `ASPNETCORE_URLS=http://+:8080`. |
| User | Non-root (`app`, uid 1654) |
| Entrypoint | `dotnet BarakoCMS.Suite.dll` |

`barako-cms` is built from `Dockerfile.suite` and carries every module except `BarakoCMS.Kubernetes`. `barako-cms-decaf` is built
from `Dockerfile` and carries the core only. Both are published by `.github/workflows/release.yml`,
which refuses to publish a version tag unless both architectures are in its manifest.

Pin a version. Do not deploy `latest`: a platform that restarts one instance can then run a
different build from its neighbour.

TLS is the platform's job. The container never terminates TLS; the platform's load balancer or
front end does, and forwards HTTP to port 8080.

## Environment variables

ASP.NET Core reads `__` in an environment variable name as a section separator, so
`JWT__Key` is the setting `JWT:Key`.

### Required

| Variable | What happens without it |
| --- | --- |
| `DATABASE_URL` or `ConnectionStrings__DefaultConnection` | Startup throws `No database connection string. Set ConnectionStrings:DefaultConnection or the DATABASE_URL environment variable.` |
| `JWT__Key` | Startup throws `JWT:Key must be configured and at least 32 characters (256 bits) for security.` A value starting `REPLACE_THIS` is also refused. |
| `AllowedHosts` | Startup throws when it is `*` or empty, unless `Security__AllowAnyHost=true`. Set it to the host names the API answers to, semicolon separated. |
| `InitialAdmin__Password` | The first boot generates a password and prints it once to the log. Set it so the first sign-in does not depend on reading a log line. A value shorter than 12 characters, equal to the user name or an example from the docs stops startup. |

Both errors above were produced by the `4.1.0` image. In those runs the exception was logged but the
process had not exited 60 seconds later, so do not count on a crash loop to tell you. Kestrel never
binds, so the platform's health check fails, and the log says why.

`DATABASE_URL` takes the `postgres://user:password@host:port/database` form managed providers hand
out. `sslmode` in the query string is honoured, and SSL defaults to `Require` when it is absent
(`ResolveConnectionString` in `barakoCMS/Extensions/ServiceCollectionExtensions.cs`). Percent-encode
special characters in the password. If both are set, `DATABASE_URL` wins.

### Set these too

| Variable | Why |
| --- | --- |
| `Database__AllowSuperuser` | The API refuses to start when its database role is a superuser, has `BYPASSRLS`, or is a member of `rds_superuser` (Amazon RDS), `azure_pg_admin` (Azure Database for PostgreSQL) or `cloudsqlsuperuser` (Cloud SQL), the roles the admin user of those services holds. Connect as a role without superuser: [the app role on a managed database](#the-app-role-on-a-managed-database) has the steps. Set this to `true` to run as the admin on purpose; the API logs one warning at each start. Blank or `false` keeps the refusal. Any other value counts as false: the refusal says it is not recognised, and a role that passes gets one warning. See [Tenancy at the database](tenancy-at-the-database.md). |
| `CORS__AllowedOrigins` | Comma-separated origins of the console and your site. The default is localhost only, so a browser on any real origin fails CORS. |
| `InitialAdmin__Username` | Defaults to `admin`. |
| `App__BaseUrl` | The public origin the API puts in links it hands out. |
| `Secrets__Key` | Protects stored webhook and connector secrets. Falls back to `JWT__Key` when unset, which couples the two, see [SECURITY.md](../SECURITY.md). |
| `BarakoCMS__Modules__Enabled` | Which modules run, comma-separated. Unset, every module in the image runs and the log says so. |

`ASPNETCORE_ENVIRONMENT` is not set in the image, so the app runs as `Production`. That is what you
want: Production applies schema with `CreateOnly` (see below) and keeps Swagger off unless
`Swagger__Enabled=true`.

`docker-compose.prod.yml` and `quickstart/docker-compose.yml` show every other setting in context.
Keep secrets in the platform's secret store (Key Vault, Secrets Manager, Secret Manager) and inject
them as environment variables.

### Behind the platform's load balancer

Rate limiting and the audit log key on the client IP. Behind a load balancer the container sees the
balancer's address unless forwarded headers are on:

```
ForwardedHeaders__Enabled=true
ForwardedHeaders__KnownNetworks__0=10.0.0.0/8
```

With `Enabled=true` and no `KnownProxies` or `KnownNetworks`, startup refuses, because a forwarded
header from an unnamed peer is whatever the client wrote. Name the network your balancer connects
from. On a platform where you cannot know that range, leave forwarded headers off and accept that
every request appears to come from the balancer, which puts all clients in one rate limit bucket
(100 requests a minute, 5 sign-in attempts per 15 minutes).

## The database

Any PostgreSQL the platform manages works. The application needs one database and a role that can
create tables in it: on a fresh database the first boot creates the whole schema.

- **Azure Database for PostgreSQL flexible server.** Requires SSL, which matches the `DATABASE_URL`
  default. **(platform docs, not tested here)**
- **Amazon RDS for PostgreSQL.** Put the task and the instance in the same VPC and allow 5432 from
  the task's security group. **(platform docs, not tested here)**
- **Cloud SQL for PostgreSQL.** Cloud Run can reach it over a private IP through a VPC connector or
  through the Cloud SQL connection, which exposes a Unix socket. For the socket, use
  `ConnectionStrings__DefaultConnection=Host=/cloudsql/<instance-connection-name>;Database=...;Username=...;Password=...`
  rather than `DATABASE_URL`, since a URL cannot carry a socket path. **(platform docs, not tested here)**

Backups are the managed database's point-in-time recovery. `db-backup` in the compose file does not
run on this path. [backup-and-restore.md](backup-and-restore.md) still applies to a restore, and
nothing is written outside the database unless you turn on S3 file storage.

### The app role on a managed database

The API refuses to start as the platform's admin user (see the `Database__AllowSuperuser` row above).
`scripts/db-app-role.sql` needs a superuser, which these platforms do not give. Run as the admin, it
stops before it changes anything and points here. Create the role by hand. Connect with `psql` as the
admin user to the API's database and run:

```sql
SET search_path = pg_catalog, pg_temp;
CREATE ROLE barako_app LOGIN;
\password barako_app
GRANT barako_app TO CURRENT_USER;
GRANT CONNECT ON DATABASE :"DBNAME" TO barako_app;
ALTER SCHEMA public OWNER TO barako_app;
```

`\password` asks for the password and sends only its hash, so the password never reaches the server
log. `GRANT ... TO CURRENT_USER` is what lets the admin hand objects to the role, because
`ALTER ... OWNER TO` needs membership in the new owner. Put `barako_app` and that password in
`DATABASE_URL`. On a new database that is all: the API creates its tables as `barako_app` on first
start.

If the API already ran on this database as the admin, stop it, run this in the same kind of session,
then start it with the new `DATABASE_URL`. It skips what an extension owns, and running it again
changes nothing.

```sql
SET search_path = pg_catalog, pg_temp;
DO $move$
DECLARE r record;
BEGIN
    FOR r IN
        SELECT format('ALTER %s %s OWNER TO barako_app',
                      CASE c.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW'
                                     WHEN 'S' THEN 'SEQUENCE' WHEN 'f' THEN 'FOREIGN TABLE' ELSE 'TABLE' END,
                      c.oid::regclass) AS stmt
        FROM pg_class c
        WHERE c.relnamespace = 'public'::regnamespace
          AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
          AND pg_get_userbyid(c.relowner) <> 'barako_app'
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid
                            AND (d.deptype = 'e' OR (c.relkind = 'S' AND d.deptype IN ('a', 'i'))))
        UNION ALL
        SELECT format('ALTER ROUTINE %s OWNER TO barako_app', p.oid::regprocedure)
        FROM pg_proc p
        WHERE p.pronamespace = 'public'::regnamespace
          AND pg_get_userbyid(p.proowner) <> 'barako_app'
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')
    LOOP
        EXECUTE r.stmt;
    END LOOP;
END
$move$;
```

**(tested on PostgreSQL 16 with an admin that has CREATEROLE and no superuser, not on the platforms)**

## Health probes

Four anonymous endpoints, mapped in `UseBarakoCMS`:

| Path | Checks | Use it for |
| --- | --- | --- |
| `/health/live` | Process memory only | Liveness |
| `/health/ready` | Database, free disk, memory, startup seed | Readiness, or the load balancer's health check |
| `/health` | Everything above plus workflow projection lag | Dashboards, not probes |
| `/health/build` | Nothing. Returns `{"sha":"<commit>"}` | Proving which build is answering |

Probe bodies are `{"status":"Healthy"}` and carry no check names. The disk check wants 512 MB free
on `/` (`HealthChecks__MinimumFreeDiskMegabytes`), and the memory check fails above 4096 MB private
memory (`HealthChecks__MaxPrivateMemoryMegabytes`). Lower the second if your instance is smaller,
or liveness will never fail.

Boot is slow on purpose. The `barako-cms` image applies the schema and seeds roles and the admin
**before** Kestrel binds, so no probe answers during that window. Give the startup or first health
check a grace period: the Kubernetes manifest allows 150 seconds (`k8s/05-deployment.yaml`).

Do not point liveness at `/health`. It runs the database check, so one database restart fails
liveness on every instance at once and the platform restarts all of them (#281).

## File storage

By default uploads go into PostgreSQL (`PostgresFileStorage`, provider `postgres`). The container
writes nothing it needs to keep to its own filesystem, so a platform's ephemeral disk loses nothing
and no volume is required.

That includes Azure App Service. Files in PostgreSQL survive a restart and are shared by every
instance when you scale out, so App Service needs no Azure Blob provider and no mounted storage for
uploads.

To keep files out of the database, point the Files.S3 module at a bucket. It stays dormant until a
bucket is set:

```
Files__S3__Bucket=my-bucket
Files__S3__Region=eu-west-1
Files__S3__AccessKey=...
Files__S3__SecretKey=...
```

`ServiceUrl` targets an S3-compatible service instead of AWS, and `PublicBaseUrl` serves public
files from the bucket or a CDN rather than through the API. [BarakoCMS.Files.S3/README.md](../BarakoCMS.Files.S3/README.md)
has every option.

The current section is `Modules:Files.S3`, and `Files:S3` is a deprecated root section that still
works and logs a warning. The environment variable for the current section contains a dot
(`Modules__Files.S3__Bucket`). Some platforms reject a dot in a variable name, and Azure App Service
on Linux is reported to replace it **(platform docs, not tested here)**. The `Files__S3__*` form
above avoids the question. Azure Blob is not supported, and there is no Azure Blob provider. Google
Cloud Storage is not supported directly either; GCS has an S3-compatible XML API, which has not been
tried with this module. For an object store on any platform, use the Files.S3 module with
`Files__S3__ServiceUrl` pointed at an S3-compatible service.

The Files.S3 client takes an access key and secret. It does not read an IAM role, managed identity
or workload identity, so on AWS create a user or key for it and store the pair as secrets.

## Scaling out

Running more than one instance against the same database is a supported case, and the parts that
would race are already serialised in Postgres:

- **Schema application is safe across instances.** Startup takes a blocking Postgres advisory lock
  (`SchemaApplyLock`, key `8242026003`) around the module schema preflight and Marten's
  `ApplyAllConfiguredChangesToDatabaseAsync`. A second instance starting at the same moment waits,
  then finds nothing to do. The lock is held on its own session, so an instance that dies mid-apply
  releases it when its connection drops. `SchemaApplyLockTests` covers it.
- **Projections run once.** The async daemon runs in `HotCold` mode, which takes an advisory lock per
  projection, so one instance runs each. That is what stops a workflow email or webhook firing once
  per instance.
- **The scheduled-content and workflow-run retention sweeps** use `pg_try_advisory_lock`, so one
  instance does each tick.
- **The collection sync sweep** takes its own `pg_try_advisory_lock` key, so one instance sweeps. Each
  run, from the sweep or from `POST /api/collection-syncs/{slug}/run`, also holds an advisory lock on
  its tenant and content type, so two instances never fill one collection at the same moment. See
  [collection-syncs.md](collection-syncs.md).
  - During a rolling deploy from 4.5.0 the older instance does not take the per-collection lock, so
    a run on it can still overlap one on the newer instance and fail with a 500 until the older
    instance is gone.
  - These are session locks. Behind a pooler in transaction mode the unlock can land on a different
    backend than the lock did. The lock then stays held: runs of that collection answer 409 and the
    sweep skips it until that backend is recycled. Use session pooling.

Two instances of `4.1.0` started together against an empty database both came up healthy, with one
admin user created. That is one run, not a proof.

What does not coordinate across instances:

- **Rate limits are per instance.** They are held in memory, so with three instances a client gets
  up to three times the limit.
- **A revoked session keeps working for up to 30 seconds** on another instance. A password change,
  an administrator's password reset or turning on MFA revokes the user's tokens, and the instance
  that handled it clears its cached session epoch at once (`RevokeRefreshTokens`). Every other
  instance holds its cached copy for `SessionEpochService.CacheDuration`, 30 seconds.
- **Rolling deploys overlap.** While an old and a new instance run side by side, both can process
  the workflow projection, so an action can fire twice. If that is unacceptable, stop old instances
  before starting new ones and accept the downtime. `k8s/05-deployment.yaml` explains the same
  trade-off.

## Upgrades and migrations

Production applies schema with Marten's `AutoCreate.CreateOnly`. It creates anything missing and
never alters or drops an existing object. A fresh database needs no migration step, and most
upgrades need none either. An upgrade that needs a change to an existing object refuses to start
rather than attempting a live migration, and a module that wants such a change is named in the log
by the module schema preflight.

When a release needs a SQL step, it ships under `migrations/<version>/` and inside the image. From
4.6.0 the image applies it: `db-migrate`, run as a one-off job in the same form as `db-assert`
below, runs the files this database has not had and records each in a ledger table, then creates any
table or function the build adds, so `db-assert` does not report a new document type.
[migrations.md](migrations.md) describes it. The job form on each platform is not tested here. The job runs with the same `AllowedHosts` and
`InitialAdmin` settings as the service, because the host checks run before the command starts.

The order is the same as on a VM. Run `db-migrate --status` as a job first; it only reads, so the
service can stay up. If it exits 0 there is nothing to apply. If it exits 1, stop the service (stop
the app, or set the instance or task count to zero), run `db-migrate`, run `db-assert`, then roll
out the new image. `db-migrate` must not run while the old revision serves: a file waits on the
locks the API holds, and an index built `CONCURRENTLY` does not finish while the API has a
transaction open, so the job would sit there until the platform kills it. A platform that will not
let you stop the service without deleting it leaves two choices: take the service out of rotation
some other way and stop its instances, or apply the pending files yourself in a window you control.
There is no supported way to run a pending file under a serving API, except the few whose header
says they may go in under the old build ([migrations.md](migrations.md) names them).

A job the platform kills is not cancelled cleanly. See "A run that was killed" in
[migrations.md](migrations.md) for what the database is left doing and how to find it.

With an older image, or to apply one file by hand, run it from anywhere with `psql` and network
access (Cloud Shell, a bastion, a one-off task):

```bash
psql "$DATABASE_URL" -v ON_ERROR_STOP=1 -f migrations/<version>/<file>.sql
```

A few files need a superuser and take a pinned search path. See
[Database roles](deploy-in-production.md#database-roles) for which.

To check the schema without starting the server, run the image with `db-assert` as a one-off job
(an App Service WebJob, a one-off ECS task, a Cloud Run job) with the same connection string and JWT
key the service uses:

```bash
docker run --rm \
  -e ConnectionStrings__DefaultConnection="$CONNECTION_STRING" \
  -e JWT__Key="$JWT_KEY" \
  ghcr.io/baryodev/barako-cms:<version> db-assert
```

Exit code 0 means the schema is current. Non-zero prints the statements still outstanding. `db-patch`
and `db-apply` take the same form; see [upgrading-to-4.0.md](upgrading-to-4.0.md) for what each does.

Images up to and including `4.1.0` ignore the argument and start the web server against that
database instead, which was confirmed on `4.1.0`. Use a tag newer than `4.1.0` for this step even
when the version you deploy is older. That newer images answer the command is read from
`BarakoCMS.Suite/Program.cs` (#759), not run here against a published image. The job form on each
platform is also not tested here.

## Per platform

The sections above apply everywhere. What follows is only what differs.

### Azure App Service with Azure Database for PostgreSQL

- Create a Linux web app from a container, image `ghcr.io/baryodev/barako-cms:<version>`, public
  registry.
- Set `WEBSITES_PORT=8080` so App Service routes to the right port. **(platform docs, not tested here)**
- Put the variables above in App settings, secrets as Key Vault references.
- Set the health check path to `/health/ready`. **(platform docs, not tested here)**
- Scale out in the App Service plan. See "Scaling out" for what that means here.
- Use the `Files__S3__*` form for S3 settings, not the dotted one.
- Uploads stay in PostgreSQL by default and are durable here. Azure Blob is not supported.

### AWS Fargate with RDS

- One ECS service, one task definition, container port 8080, behind an Application Load Balancer.
- Set the target group health check to `/health/ready` on port 8080.
- Do not use an ECS container health check that shells out to `curl` or `wget`. Neither is in the
  image (checked on `4.1.0`). Use the load balancer's check instead.
- Inject secrets from Secrets Manager or Parameter Store in the task definition.
- Set the ALB health check grace period on the service long enough to cover boot. **(platform docs,
  not tested here)**
- Fargate offers arm64 (Graviton), and the image runs there.

### Google Cloud Run with Cloud SQL

- Deploy `ghcr.io/baryodev/barako-cms:<version>` with container port 8080. Cloud Run sets `PORT=8080`
  by default, which matches. If your Cloud Run does not pull from ghcr.io directly, mirror the image
  into Artifact Registry. **(platform docs, not tested here)**
- Configure a startup probe and a liveness probe as HTTP probes on `/health/live`. Cloud Run has no
  separate readiness probe. **(platform docs, not tested here)**
- **Keep CPU allocated outside requests and set a minimum of one instance.** The workflow projection,
  scheduled publishing, token cleanup and retention sweeps are background services. With request-only
  CPU they are throttled between requests, and with scale to zero they do not run at all.
  **(platform docs, not tested here)**
- Connect to Cloud SQL as described under "The database".

## Not covered here

- Nothing on this page has been deployed to App Service, Fargate or Cloud Run by this repository.
  The application behaviour was checked against the code and the published image; the platform steps
  were not run.
- The console, [barakoBrew](https://github.com/BaryoDev/barakoBrew), deploys from its own repository.
  Put its origin in `CORS__AllowedOrigins`.
- `k8s/` is for a Kubernetes cluster you run, managed or not. Its probes and secrets match this page.
