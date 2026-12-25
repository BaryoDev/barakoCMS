# Upgrading from 5.9 to 6.0

6.0 is a major release. This page lists every change you have to act on, each with the setting or
code to change and the pull request or issue that made it. Read it top to bottom once before you
start, then use the headings as a checklist.

## Which version you can upgrade from

Upgrade to 6.0 from **5.9.0**, the start CI proves, with the released 5.9.0 image pinned by digest.
The files under `migrations/6.0.0/` follow it, among them the rollup marks table, the rollup sweep
state table, an index on `createdAt` for rollup windows, a column and index for reading an entry by
its slug, the table of stored totals of public lists, the workflow execution log table, the
table of each tenant's installed solution package, the table of the file it installed
([solution-packages.md](solution-packages.md)) and the table of stored test cases (`tests` in
[delivering-a-client-project.md](delivering-a-client-project.md)), which are core's, and the Import module's
table of kept sheets and its table of background import jobs. `db-migrate` applies them in the upgrade below. A host that does not
run the Import module skips the last two. 5.10.0 ships no file, so a 5.10.0 database has the same
schema as a 5.9.0 one. CI does not start from 5.10.0 or any other 5.x release. For any other 5.x
release, run `FROM_VERSION=<yours> scripts/upgrade-check.sh --list` from a checkout of the 6.0
release first. A list of only the 6.0.0 files means the schema is the one 5.9.0 has. A file from an
earlier folder applies too, before the 6.0.0 ones.

A database from 4.x or from an earlier 5.x release still runs through the plan in
`migrations/`, and the `Upgrade from 4.x` job still starts from 4.9.0 and 4.1.0. That job proves
the files apply and roll back. It does not seed the data below, and the 6.0 steps on this page
(the app role, the start checks) are not part of what it exercises. Go to 5.9.0 first and come
back here as a 5.9 install, with [upgrading-to-5.0.md](upgrading-to-5.0.md) for a 4.x database and
[upgrading-to-4.0.md](upgrading-to-4.0.md) for a 3.x one.

The `Upgrade from 4.x` job (`scripts/upgrade-check.sh`) runs this on a real database:

1. It builds the working tree, starts Postgres, checks the image's build commit matches the
   `v5.9.0` tag, and starts the 5.9.0 image.
2. It seeds data through the 5.9 API: a content type whose entries are event sourced and one whose
   entries are plain documents, with entries in each (the event sourced one created, published and
   edited, so its stream holds three events), a workflow that sets a field on create, a role, a
   group, a redirect, a connector, a station, an API key, and a second tenant with CDN purge
   settings and an entry of its own. It reads each record back, comparing its fields to what it
   sent.
3. It stops 5.9.0 and checks `db-assert` passes on the core host and on the Suite host, since there
   is no migration to apply.
4. It boots the Suite in Production, signs in, and reads every seeded record back through the API.
5. It appends an event to the stream that already existed and waits for the projection daemon to
   resume.
6. It creates a new entry to prove the stored workflow still runs, and reads the second tenant
   back.
7. It stops the new build, boots 5.9.0 again against the same database, and reads every seeded
   record back from 5.9.0.

If a step here stops being true, that job goes red. What it cannot seed is listed under
"What CI does not seed" at the end.

## Before you start

Take a backup, and check you can restore it ([backup-and-restore.md](backup-and-restore.md)). The
remedy for a failed upgrade is a restore.

Then work through the next five sections: "Settings to change before you upgrade", "Limits and
checks that start differently", "The upgrade", "Going back to 5.9" and "Code that stops
compiling". The first two are things 6.0 refuses to start without, or starts differently. The
third and fourth are the steps and the way back. The fifth is code. "What CI does not seed"
follows them and says what the upgrade check cannot cover.

## Settings to change before you upgrade

**Run the app role job before `db-migrate` or `db-assert`, and set `DB_APP_PASSWORD`
([#1447](https://github.com/BaryoDev/barakoCMS/pull/1447)).** `docker-compose.prod.yml` and
`quickstart/docker-compose.yml` refuse to start without `DB_APP_PASSWORD`, because the API
connects as the app role `DB_APP_USER` (default `barako_app`) and no longer as the database owner.
Pick a random value that differs from `DB_PASSWORD`. With `docker-compose.secrets.yml`, add
`secrets/db_app_password` and change `secrets/db_connection_string` to the app role's user and
password. A deployment that sets `DATABASE_URL` points it at the app role too. On a 5.x volume the
role does not exist yet, so the order matters (the commands are in "The upgrade" below). The job
refuses an owner password that is an example value or equals `DB_APP_PASSWORD`, so set a real
`DB_PASSWORD` first. `docker-compose.hub.yml` runs the same job and needs `DB_APP_PASSWORD` too
([#1450](https://github.com/BaryoDev/barakoCMS/pull/1450)). For a Kubernetes install,
`k8s/04-role-job.yaml` creates the role and `k8s/02-secret.yaml` connects as it.

**A Production host that connects as a superuser needs `Database:AllowSuperuser=true`
([#1450](https://github.com/BaryoDev/barakoCMS/pull/1450)).** The API stops at start when its role
is a superuser, has `BYPASSRLS`, or belongs to `rds_superuser`, `azure_pg_admin` or
`cloudsqlsuperuser`. Connect as a role without those, which `scripts/db-app-role.sql` creates. To
run as a superuser on purpose, set `Database__AllowSuperuser` to `true`. In `BarakoCMS.Testing`, a
`BarakoTestHost` run as Production against a superuser container sets
`o.Settings["Database:AllowSuperuser"] = "true"`. A host you build by hand with `AddBarakoCMS` has
to register an `IHostEnvironment` to count as Development, since every start guard reads
Development from it and a host with none counts as Production.

**List your host names in `AllowedHosts`, and choose a first admin password that is not an example
([#1433](https://github.com/BaryoDev/barakoCMS/pull/1433)).** Outside Development, `AllowedHosts`
set to `*`, `0.0.0.0`, `[::]` or empty stops start. Set it to the names the API answers to, for
example `api.example.com`, separated by `;`. To accept any host on purpose set
`Security__AllowAnyHost` to `true`, which logs one warning. A Kubernetes `httpGet` probe sends the
pod address as `Host`, so add a `Host` header to the probe once you list real hosts (the shipped
`k8s/05-deployment.yaml` does). `InitialAdmin:Password`, when set, must be at least 12 characters,
must not equal the user name or email, and must not be an example value such as
`changeme-in-production`. Left unset, the first boot still generates one. In tests,
`BarakoTestHost` defaults `AllowedHosts` to `localhost;127.0.0.1`.

**Replace an example JWT key or database password
([#1442](https://github.com/BaryoDev/barakoCMS/pull/1442)).** Outside Development the app refuses
to start on a `JWT:Key` copied from the compose files, the quickstart `.env.example` or the docs,
and on an example database password (`postgres`, `change-me-to-a-strong-password`,
`changeme-in-production`, `local-only-password`, `password`, or anything starting `REPLACE_THIS`)
in `ConnectionStrings:DefaultConnection`, `DATABASE_URL` or `PGPASSWORD`. The error names the
setting and never repeats the value.

**Pin `BARAKO_TAG` in `docker-compose.hub.yml` and `quickstart/docker-compose.yml`
([#1442](https://github.com/BaryoDev/barakoCMS/pull/1442)).** It is required now, for example
`BARAKO_TAG=6.0.0` in `.env`.

**Move credentialed connectors to https
([#1475](https://github.com/BaryoDev/barakoCMS/pull/1475)).** A connector with a bearer token,
Basic auth, an API key header or OAuth2 client credentials no longer sends them over plain `http`,
except to a host and port listed in `Webhooks:AllowedHosts`. Loopback is not exempt. The probe,
sends, fetches and the token request to `TokenUrl` are refused before any secret is read. Change
each credentialed connector's `baseUrl` and `TokenUrl` to `https`, or list an internal receiver
you run in `Webhooks__AllowedHosts__0`. A connector with `auth` set to `None` is unchanged.

**Check that a saved query or request does not have a slug ending in a line feed
([#1461](https://github.com/BaryoDev/barakoCMS/pull/1461)).** A name, slug, handle, locale, email
or similar value that ends with a line feed is refused now, where it used to be accepted. A saved
query or request definition with such a slug can no longer be opened by that slug: rename or
remove it before upgrading. An entry whose slug or email field holds such a value keeps it on an
edit that sends it back unchanged. The API contract moves from 16 to 17, ExternalAuth's from 1 to
2 and Files' from 2 to 3. Deploy a barakoBrew that accepts 17 before or with 6.0.

**Check workflow action labels and share link paths for invisible characters.** A share link `path`
and a workflow action `label` that hold a format character outside the basic plane are refused now,
as the same kind of character inside the basic plane already was (a zero width joiner, so an emoji
joined with one, is refused already). That includes the tag characters (U+E0020 to U+E007F) the flags
of England, Scotland and Wales are built from, so a label or a path that carries one of those flags
is refused. `POST /api/contents/{id}/share-links` answers 400 for such a path. A workflow whose action
label holds one is refused wherever a workflow is checked: `POST /api/workflows`,
`PUT /api/workflows/{id}`, `POST /api/workflows/validate`, `POST /api/config/apply` and
`POST /api/config/plan`, `POST /api/config/packages/plan` and `POST /api/config/packages/install`,
`POST /api/tenants/import`, and a `Seed:File` applied at start. One such label refuses the whole
document, and that includes a tenant's own export or archive brought back unchanged. The answer names
the workflow and the field, as in `'Name': actions[0].label: A label is plain text, with no markup,
control, format or separator characters`, under the `workflows` section. Change the label where the
workflow is stored and export again, or correct the label in the document. A stored link keeps opening
and a stored workflow keeps running, lists and can be switched on and off.

For a seed file the host does not stop. The seeder logs `[Background] Data Seeder Failed!` with the
error (`Seed:File could not be applied to the default tenant: workflows: 'Name': actions[0].label: ...`),
and `/health/ready` stays unhealthy (`Startup seeding failed: InvalidOperationException.`) until the
file is corrected, which is what any other seed file that cannot be applied does. A JSON body with a
lone surrogate escape was refused as unreadable before and still is. This is part of the move to 17:
the number does not move again.

**Send a timestamp with a plain HMAC inbound webhook
([#1385](https://github.com/BaryoDev/barakoCMS/issues/1385)).** 5.8.0 deprecated an `Hmac` inbound
webhook with no `TimestampHeader`, and 6.0 refuses it. The verifier answers `BadSignature`, so the
receiver answers 401, even when the signature over the body is correct. The log line says the
request was refused and names the receiver. Name a `TimestampHeader`, so the sender signs
`{timestamp}.{body}` inside the five minute window. A sender that cannot send a timestamp needs a
receiver that sets `AllowBodyOnlySignature` to `true` on the `InboundWebhookRequest` it builds, in
code, which keeps the body-only check. There is no connector setting for it. Svix is unchanged.

**Add `BarakoCMS.Kubernetes` if you read cluster status
([#746](https://github.com/BaryoDev/barakoCMS/issues/746)).** `GET /api/monitoring/k8s` is not part
of the core any more, so the core carries no Kubernetes client. The route, `KubernetesClientProvider`
and the monitor moved to the new `BarakoCMS.Kubernetes` package, with the same capability
(`view_monitoring`), the same response and an HTTP contract version of 1. This is a change to the
admin API contract, which is 17 in 6.0 either way. Neither published image includes the module, so
`barako-cms` and `barako-cms-decaf` both answer 404 for the route. If you read cluster status, run
your own host with the package referenced, the way you add any module that is not in the image
(section 9 of `docs/delivering-a-client-project.md`), and restart:

```sh
dotnet add package BarakoCMS.Kubernetes
```

If `BarakoCMS:Modules:Enabled` is set, add `Kubernetes` to it. The `Kubernetes__Enabled` switch is
unchanged and still off by default. Without the module, a host that has `Kubernetes:Enabled` set to
`true`, in configuration or as a setting saved through `POST /api/settings`, logs one warning at startup
naming the package, and `POST /api/settings` refuses a
`Kubernetes__` key with a message that names it. Saving `false`, or an empty value, is still
accepted for a switch that was stored earlier, so it can be turned off. The monitor and the client
provider log under `BarakoCMS.Kubernetes` now, so move any Serilog override you had for
`barakoCMS.Infrastructure.Services`. barakoBrew already hides its Kubernetes panel
on a 404 from the route, so the console needs no change.

## Limits and checks that start differently

**Kestrel limits are tighter ([#1443](https://github.com/BaryoDev/barakoCMS/pull/1443)).** The
request headers timeout is 15 seconds (the framework default is 30). `MaxConcurrentConnections` is
10000 and `MaxConcurrentUpgradedConnections` is 1000 (the framework default is unlimited). A node
that held more raises `Kestrel:Limits:MaxConcurrentConnections` or
`Kestrel:Limits:MaxConcurrentUpgradedConnections`, for example for more than 1000 realtime
WebSocket clients at once. The host now binds `Kestrel:Limits:*` over these values, so an existing
`Kestrel:Limits` entry starts to apply. `Kestrel:Limits:MaxRequestBodySize` is refused at start,
with a message naming `RequestLimits:MaxBodyBytes`, the one body size key. A zero or negative
connection cap, headers timeout, keep-alive timeout or `RequestLimits:MaxBodyBytes` is refused at
start with a message naming the key. The caps are per process, so behind Caddy they count the
proxy's connections, not users. The AI embedding client now has a 30 second timeout and a 1 MB
response cap, and a webhook response body read has a deadline.

**Semantic search ranks in the database when pgvector is there
([#621](https://github.com/BaryoDev/barakoCMS/issues/621)).** A host on the pgvector image with the AI
module on makes `barako_ai_embedding_vectors_768` after start and copies the stored embeddings into
it. Nothing about the routes or responses changes, and a host without the extension keeps ranking in
the application. The ranking is exact and no approximate index is built in this release. If your embedding model does not make 768 values, nothing breaks: search and indexing
keep using the stored documents, as before, until you set `Modules:AI:EmbeddingDimensions` to the
model's length and restart. That is enough, because the copy at start takes the stored documents of
that length. Index a type again only if you changed the model, with `POST /api/ai/reindex`, which walks the
entries of a type or of the tenant in the background and keeps its jobs in `mt_doc_ai_reindex_jobs`
(`migrations/6.0.0/ai-reindex-jobs.sql`, made by `db-migrate`). See
[Semantic search in the database](deploy-in-production.md#semantic-search-in-the-database).

**A semantic search that reaches the command timeout answers 503, and the route has opt-in limits.** A
database read of a search that reaches the connection string's command timeout (30 seconds unless it
says otherwise) now answers 503 with `Retry-After` where it answered 500. Four settings are new and change
nothing until set: `Modules:AI:SemanticSearchTimeoutSeconds` shortens that timeout for these reads, and
`SemanticSearchMaxConcurrentPerTenant` and `SemanticSearchMaxConcurrent` (0 is off) limit how many searches
read the database at once. With a limit on, a search waits up to `SemanticSearchQueueSeconds` for a place and then answers
429 with `Retry-After`. The AI module's HTTP contract moves from 3 to 4. What a search that runs returns does
not change. A site that treats a refused search as no results should retry after `Retry-After`. For a
public site the advised values are 4 per tenant, 8 for the process and a time limit of 5 seconds for a large
type. See [Limits on semantic search](deploy-in-production.md#limits-on-semantic-search).

**A step that resumes on a callback needs an https URL
([#1268](https://github.com/BaryoDev/barakoCMS/issues/1268)).** No 5.x release runs `ResumeOn` on a
`Request`, `Webhook` or `Publish` step: 5.10.1 does not have it on `Request`, and an older build runs
a step that names `ResumeOn` as a plain one. So this reaches only a stored step that carries
`ResumeOn: callback` as a stray parameter and now starts to use it. In 6.0 such a step sends a
one-time address that anyone who reads it can use, so it is refused an `http` URL, with or without a
`Secret`. Saving it fails on `actions[n].parameters.Url` for a `Webhook` and a `Publish`, and on
`actions[n].parameters.Request` for a `Request`, whose address is its connector's base URL (read at
save when the request and the connector are stored). A step stored before the rule is refused when
it is sent, whatever its URL template resolves to, with no request made. A `Webhook` or a `Request`
step fails for good and its delivery row records the reason. A `Publish` message is dead-lettered in
the outbox with the same reason, and its run stays parked until its deadline. The reason reads "A
step that resumes on a callback sends a one-time address, so it must use an https URL. Set
`Webhooks:AllowInsecureSignedUrls` to true to allow http." Change the URL (or the connector's base
URL) to `https`, or set `Webhooks:AllowInsecureSignedUrls` to `true`. That setting is deployment
wide: it also lets a `Webhook` or `Publish` with a `Secret` post a signed body over `http`, and it
leaves the callback address and the body readable by anyone on the network path, so use it only for
a lab with a loopback receiver. See [webhooks.md](webhooks.md#signed-deliveries-need-https).

**The shipped compose files run read-only and non-root
([#1442](https://github.com/BaryoDev/barakoCMS/pull/1442)).** All four compose files set a
read-only root file system, drop every Linux capability (Caddy adds `NET_BIND_SERVICE`, Postgres
adds `CHOWN`, `DAC_OVERRIDE`, `FOWNER`, `SETGID` and `SETUID`, the backup container adds `SETUID`
and `SETGID`), set `no-new-privileges`, and set a memory limit and a process limit. The API
runs as uid 1654 with `/tmp` and `/home/app` as tmpfs mounts, and `k8s/05-deployment.yaml` sets
the matching `securityContext`. Postgres, Caddy and the backup container still start as root and
carry the label `org.barakocms.hardening.root` with the reason. The limits are variables:
`API_MEM_LIMIT`, `API_PIDS_LIMIT`, `API_TMP_SIZE`, `DB_MEM_LIMIT`, `DB_PIDS_LIMIT`,
`EXTENSIONS_MEM_LIMIT`, `EXTENSIONS_PIDS_LIMIT`, `BACKUP_MEM_LIMIT`, `BACKUP_PIDS_LIMIT`,
`PROXY_MEM_LIMIT` and `PROXY_PIDS_LIMIT`. A value of `0` or `-1` removes a limit, so run
`bash scripts/check-compose-hardening.sh --env-file .env docker-compose.prod.yml` before
`docker compose up`; it fails on a missing or non-positive limit. Raise `API_MEM_LIMIT` before a
large import. The backup container writes under `/tmp`, and the optional off-host S3 copy installs
`curl` at start and needs `BACKUP_READ_ONLY=false`. A copy of a compose file you edited has to
carry the same settings, or you lose them.

**The API port is published on `127.0.0.1` only
([#1442](https://github.com/BaryoDev/barakoCMS/pull/1442)).** `docker-compose.yml` and
`quickstart/docker-compose.yml` publish `127.0.0.1:5005:8080`. In the quickstart set
`API_BIND=0.0.0.0` to reach it from another machine, and put TLS in front first.

**The container health check is the binary
([#1442](https://github.com/BaryoDev/barakoCMS/pull/1442)).** `dotnet barakoCMS.dll --health-probe [path]`
asks `http://127.0.0.1:<port>` (the port from `ASPNETCORE_URLS`, default 8080), sends the first
non-wildcard `AllowedHosts` entry as `Host`, defaults to `/health/live`, and exits 0 on a 2xx and
1 otherwise. `BARAKO_HEALTH_PROBE_TIMEOUT_SECONDS` changes its 3 second timeout.

**Response headers are stricter ([#1433](https://github.com/BaryoDev/barakoCMS/pull/1433)).**
Outside Development the Content-Security-Policy adds `frame-ancestors 'none'`, `base-uri 'self'`,
`form-action 'self'` and `object-src 'none'`. Every response adds `Permissions-Policy` (camera,
microphone, geolocation, accelerometer, gyroscope, magnetometer, payment and usb off),
`Cross-Origin-Opener-Policy: same-origin` and `Cross-Origin-Resource-Policy: same-origin`. File
downloads (`/api/files/{id}` and `/api/public/files/{id}`) send `Cross-Origin-Resource-Policy:
cross-origin`, so a front end on another origin still loads stored images and media. Caddy no
longer sends `Server` or `Via` headers ([#1445](https://github.com/BaryoDev/barakoCMS/pull/1445)).
A front end that embedded the API in a frame, or read a response cross-origin outside the file
routes, needs a check.

**`db-migrate` creates the tables a release adds
([#1471](https://github.com/BaryoDev/barakoCMS/pull/1471)).** After the ledger run it creates the
tables, functions and indexes the loaded modules declare that are missing entirely, so `db-assert`
passes before the API starts. A table that exists is never altered. `db-migrate --status` lists
each missing table as `pending    create <name>`.

**Analyze keeps the file for 24 hours.** The Import module's analyze now stores the uploaded file,
private to the user and the tenant, and answers with `sheetId` and `sheetExpiresAt` beside the
preview, so the import can name the file instead of receiving it again. Nothing about sending the
file changes. A host that does not want the file stored sets `Import:KeepSheets=false`, and analyze
answers with no `sheetId`. The kept files are bounded by `Import:MaxStoredSheets` (10 per user and
tenant) and `Import:MaxStoredSheetsPerTenant` (100), and by size: `Import:MaxStoredSheetBytesPerTenant`
(200 MiB) and `Import:MaxStoredSheetBytes` (1 GiB across tenants). A sheet that would pass either is
previewed with no `sheetId`. See
[spreadsheet-import.md](spreadsheet-import.md#importing-by-id).

**A kept sheet over 500 rows imports in the background.** `POST /api/import/spreadsheet` with a
`sheetId`, no file and no `dryRun` answers 202 with a `jobId` once the sheet holds more than 500 data
rows (`Import:InlineRows`), and `GET /api/import/jobs/{id}` reports the job. Analyze now refuses a
sheet that uses more than 50,000 rows (`Import:MaxSheetRows`), which it used to preview, so the
Import module's `HttpContractVersion` moves from 1 to 2. Sending the file works as before. See
[spreadsheet-import.md](spreadsheet-import.md#importing-in-the-background).

**Two metrics appear sooner ([#1414](https://github.com/BaryoDev/barakoCMS/pull/1414)).**
`barakocms_api_key_refusals_total` shows at 0 from the first request and
`barakocms_auth_mail_dropped_total` from start, instead of at the first refusal or drop.

**Secrets can be files ([#1445](https://github.com/BaryoDev/barakoCMS/pull/1445)).** The API reads
`BARAKO_SECRETS_DIR` (default `/run/secrets`) as configuration, one file per key with `__` as the
section separator, and a file wins over an environment value. If a directory by that name exists
on your host with files in it, they now apply. A custom host opts in with
`builder.Configuration.AddSecretFilesFromEnvironment()` right after `WebApplication.CreateBuilder`.

**Rules read an entry that was never moved as being in its type's initial state
([#1393](https://github.com/BaryoDev/barakoCMS/issues/1393)).** An entry with no stored lifecycle
state, one written before its type declared a lifecycle, used to match no state in a rule. A rule
with `inState` set to the initial state skipped it on an update, a `state` condition read it as
empty, and a `related`, `count` or `sum` condition with `state` set to the initial state did not
count it, including through `ref`. It now matches the initial state, ignoring case, the way the
transition gate and the schedule sweep read it. A rule that never fired for such an entry can start
to, and one that refused nothing can start to refuse. A create is unchanged. Before you upgrade,
list the rules that name your types' initial states and check each one against entries that were
never moved.

Options added in 6.0 that change nothing until you set them: `Content:RequireContentType`, which
refuses an entry whose content type has no definition
([#1472](https://github.com/BaryoDev/barakoCMS/pull/1472)), and the console card parts in
`ConsoleCardContent` ([#1473](https://github.com/BaryoDev/barakoCMS/pull/1473)).
[configuration.md](configuration.md) lists every key with its default and what a bad value does
([#1462](https://github.com/BaryoDev/barakoCMS/pull/1462)).

`TemplateHoles.Names` and `TemplateHoles.FirstNonPublic` in `BarakoCMS.Abstractions` throw
`TemplateScanException` for a template over the scan cap or when the scan times out. A module that
calls them catches it.

**Deleted roles, user groups, saved queries, connectors and request definitions are erased after 30 days
([#625](https://github.com/BaryoDev/barakoCMS/issues/625)).** On 5.x a delete of these only marked the
object, and nothing ever removed it. A timed sweep now erases each one that has been deleted longer
than `Retention:DeletedObjectDays` (30 by default), with its secrets for a connector, and writes
`<type>.erased` to the audit log with the reason `retention window`. On an upgraded site nothing is
erased in the first 30 days: the first start with the sweep on stores the date in a system setting
(`Retention:DeletedObjectsEnabledAt`), and an object goes only when the later of its delete date and
that date is a full window old. The log at start says how many objects of each type are already past
the window and when the first erase happens. To keep every deleted object until someone erases it,
set `Retention__DeletedObjectDays=0` before you start. Turning it to `0` later removes the stored
date, so turning it back on starts a full window again. To see what would go, list
`GET /api/roles/deleted`, `GET /api/user-groups/deleted` and the `?deleted=true` lists for queries,
connectors and requests, and restore what you want to keep.

**Sign-in behind a renderer is limited and device-checked per visitor ([#1542](https://github.com/BaryoDev/barakoCMS/pull/1542)).**
This changes behaviour with no setting change on a deployment that already sets
`RateLimiting:Renderer:Key`. A request that carries the key and one valid `X-Barako-Visitor-IP` is
counted per visitor against `RateLimiting:Auth` (5 in 900 seconds), on that visitor's own bucket,
with no shared ceiling. To bound a leaked renderer key, set `RateLimiting__Auth__Renderer__PermitLimit`
and all of the renderer's visitors are also held to that limit together. The device gate judges and
records such a visitor by the visitor's address, so a device recorded on 5.x for the renderer's address no longer
matches. A request with the key and no valid visitor records no device. When the key is set the host
refuses to start if an `IDeviceGate` registered after `AddBarakoCMS` replaces the wrapped one. A host
with no renderer key sees none of this. See `docs/deploy-in-production.md`.

**A workflow on a clock runs as the user who last saved it ([#835](https://github.com/BaryoDev/barakoCMS/issues/835)).**
A workflow saved before 6.0 has no recorded saver, so its scheduled runs read as nobody, as before,
and nothing about them changes. Once a person saves it again (a `POST`, a `PUT`, a configuration apply, or switching it on),
the definition records that person, and from the next run it acts as them: a step is refused, and
the run fails with the reason, if they no longer have the rights the steps need, are blocked or have
left the tenant. Check who last saved each scheduled workflow (`lastSavedBy` on
`GET /api/workflows`) before you rely on it. A workflow a person saved with a `ForEach` over data a
visitor cannot read was refused before and now saves when that person may read it. Switching a
workflow that runs on a clock on is now judged like a save and answers 403 with the missing rights,
including for a service principal key, since a key has no user to hold the step rights. See
`docs/workflow-runs.md`.

**An API key bound to a service principal now follows the field lists on its roles' rules.** Before, such a key skipped the `readableFields` on a Read rule and the `writableFields` on a Create or Update rule, and saw and set every field the rule covers. Now a key whose role lists `readableFields` reads only those fields, and a write to a field outside `writableFields` answers 403. A key owned by a person is unchanged, and so is a role with no field lists. What the key sees of Sensitive and Hidden fields is unchanged: Public only. Before you upgrade, find the keys this reaches, once per tenant, as a caller who holds `manage_api_keys` and `manage_roles` (a SuperAdmin does):

1. `GET /api/api-keys?pageSize=100`, then `page` until `totalPages`. Keep the items whose `servicePrincipalId` is not null and whose `revoked` is false. Go by `servicePrincipalId`, whatever `kind` says: a read-only key bound to a principal answers `kind: "readOnly"` and still acts as the principal.
2. `GET /api/service-principals?pageSize=100`. Match each key's `servicePrincipalId` to `id`, skip a principal with `disabled: true`, and take its `roleIds`.
3. `GET /api/roles?pageSize=100`. For each role in those `roleIds`, look at `permissions`. A role is flagged when an entry has `read.enabled` with a non-empty `read.readableFields`, or `create.enabled` or `update.enabled` with a non-empty `writableFields`. The entry's `contentTypeSlug` is the type that loses fields.

A key that comes out of all three needs its role's lists checked against what the integration reads and writes. Add the fields it needs to the list, or clear the list, before you upgrade. See `docs/api-key-service-principals.md`.

**Registration is counted once its tenant is known ([#925](https://github.com/BaryoDev/barakoCMS/issues/925)).**
`POST /api/auth/register` is held to `RateLimiting:Registration` per client address as before, with
the same limit and the same bucket, unless the tenant has Open sign-up and sets a `submission` policy
(`docs/multi-tenancy.md`). The count now runs after tenant resolution and authentication. A request
that those steps end first no longer spends the allowance: the 403 for a verified-domain host with a
different `X-Tenant`, the 404 for an unknown host when `Multitenancy:RefuseUnknownHosts` is on, and a
401 or 403 from the token checks for a caller with a bearer token. `RateLimiting:Global` still caps
them. `RateLimiting:Registration:Renderer` is new and counts only for a tenant that counts per visitor
behind a renderer.

**A new workflow action has no `OnFailure` until it is saved ([#1203](https://github.com/BaryoDev/barakoCMS/issues/1203)).**
`WorkflowAction.OnFailure` was `Continue` on a `WorkflowAction` a module built, and is null now. Saving
the workflow writes the policy for the action's type: `Halt` for a `Wait` step, `Continue` for every
other action. Code that compares it on an action it built and has not saved, such as
`action.OnFailure == WorkflowFailurePolicy.Continue`, still compiles and now reads false. Read the policy
after the save, or treat null as the default for the action's type. Stored workflows are unchanged.

**A field its owner can hide is no longer dropped by a config apply or the remove route.** A field
with `ShownWhenListedIn` is Public by level, but what its owner left unlisted is hidden only while
the type declares the field. A config apply that leaves one out, and the remove route on one, now
answer 400, as they do for a field above Public. Clear the setting first, then drop the field.
This tightens a check inside 6.0, so a config document that left such a field out needs the
setting cleared in an earlier apply.

## Exporting and importing content

`GET /api/portability/export` and `POST /api/portability/import` are removed, as
[#1384](https://github.com/BaryoDev/barakoCMS/issues/1384) promised. Both now answer 404. Use
`GET /api/config/export`, `POST /api/config/plan` and `POST /api/config/apply`. Content types and
entries are the `contentTypes` and `contents` sections of one document, and `BarakoCMS.Portability`
goes to 5.0.0.

- **Export.** `GET /api/config/export?sections=contentTypes,contents` replaces the old export. Add
  `&types=article,author` to export only those types and their entries (at most 100 names of 200
  characters each, and a blank `types` answers 400). A document the old route
  wrote (`version` 1, with `contentTypes` and `contents` as arrays) is still accepted by plan and
  apply.
- **Roles.** A role that imported needs `manage_config` as well as `import_content`. It needs no
  `export_content`, and it can still plan. Check the roles of every user or script that called the
  old routes before you upgrade, since without `manage_config` the new routes answer 403.
- **Error keys.** A refused record was named `contents[i]` or `contentTypes[i]`. It is now named by
  its key in the document, in single quotes: the type name for a type, and `'#2'` for the third
  record of the `contents` array. A script that matched on the old keys needs the new ones.
- **A plan answers 200.** The old import answered 400 with its errors. `POST /api/config/plan`
  answers 200 and lists the errors in its body, so read `errors` and not the status. An apply that
  would refuse the same record is refused and writes nothing.

## The upgrade

Check `PROXY_ADDRESS` in your `.env` first. Caddy's default address on the `proxy` network moves
from `10.87.51.2` to `10.87.51.14`, the last usable address of the subnet. The app starts before
Caddy and Docker gives it the lowest free address, so Caddy at `10.87.51.2` fails with `Address
already in use` whenever the app starts first. With no `PROXY_ADDRESS` in `.env` there is nothing to
do: the last `up -d` below recreates `caddy` and `app`, and the network itself does not change. If
your `.env` sets `PROXY_ADDRESS`, set it to the last usable address of your `PROXY_SUBNET` (one below
the broadcast address, `.14` in a `/28`), or remove the line to take the default
([deploy-in-production.md](deploy-in-production.md#client-ips-behind-caddy)).

With 5.9 stopped, run the app role job, then `db-migrate`, then `db-assert`, then start 6.0. With
compose, from the directory holding your compose file and `.env`, after setting `BARAKO_TAG` and
`DB_APP_PASSWORD`:

```bash
docker compose -f docker-compose.prod.yml pull
docker compose -f docker-compose.prod.yml stop app
docker compose -f docker-compose.prod.yml run --rm postgres-extensions
echo "job exit code: $?"
```

Carry on only when the exit code is 0. On a 5.x volume the app role does not exist until the job
has run, so `db-migrate` and `db-assert` cannot sign in before it, and once it exists they fail as
a non-owner until the job has run. Then:

```bash
docker compose -f docker-compose.prod.yml run --rm --no-deps app db-migrate --status
docker compose -f docker-compose.prod.yml run --rm --no-deps app db-migrate
docker compose -f docker-compose.prod.yml run --rm --no-deps app db-assert
docker compose -f docker-compose.prod.yml up -d
```

From 5.9.0 `--status` lists the 6.0.0 files. `db-migrate` applies them, records them and
creates any table the 6.0 modules declare that is missing. The index file builds `CONCURRENTLY`,
outside a transaction, and waits for every transaction older than itself, which with 5.9 stopped is
none. A build that is interrupted leaves an invalid index and `db-migrate` exits 1;
[migrations.md](migrations.md#an-index-build-that-was-interrupted) has the fix. `db-assert` exits 0
when the schema is what 6.0 declares. [deploy-in-production.md](deploy-in-production.md#upgrading) has the
same steps with the reasons, and [migrations.md](migrations.md) explains the ledger.

`core/6.0.0/content-missing-search-text-index` adds the index that lets a start find the entries with no search text
without reading the others. It builds `CONCURRENTLY` too. An upgraded database without it keeps the slow check at
every start, which on a large site can fail the seed.

`core/6.0.0/content-schedule-index` adds the index the scheduled publishing check reads, so a check
looks only at the entries with a publish, unpublish or sensitivity time. It builds `CONCURRENTLY`
too. An upgraded database without it keeps reading every entry on each check.

`core/6.0.0/content-list-columns` adds the columns and indexes that an entry is read by its slug with
and a plain public list is read and counted from. It rewrites the content table under an exclusive
lock, so its time grows with the number of entries and it needs free disk for a second copy of that
table. It adds the slug key too, so `core/6.0.0/content-slug-key` is recorded as already done, and
`core/6.0.0/content-list-vacuum` vacuums the table afterwards.

`core/6.0.0/content-list-counts` then counts every published Public and Members entry once into
`barako_list_counts`, which a plain public list reads its total from, and adds the triggers on the
content table that keep it. It does not rewrite the table. Run it as the owner of the content table,
which the app role is. [migrations.md](migrations.md#rolling-back) has the rollbacks.

Fast public search is not part of the upgrade. `db-migrate` creates nothing for it, and the `search-signatures`
command installs its tables only when you run it ([migrations.md](migrations.md#fast-search-tables)).

A new migration does not need a superuser from 6.0. Run ad hoc SQL as the app role, never as the
owner ([#1449](https://github.com/BaryoDev/barakoCMS/pull/1449)). The hand-run migrations that
still need one run with `PGOPTIONS='-c search_path=pg_catalog,pg_temp'`; `scripts/upgrade-check.sh
--list` prints them that way.

A restore changes too ([#1449](https://github.com/BaryoDev/barakoCMS/pull/1449)). It runs the
owner job first, drops the `CREATE EXTENSION` and `COMMENT ON EXTENSION` lines from the stream, and
loads the dump as the app role, so the app role owns what it creates. `scripts/restore-db.sh` does
this, and [backup-and-restore.md](backup-and-restore.md) has the commands.

To print the files a database needs, from a checkout of the 6.0 release, with `FROM_VERSION` set to
the release the database is on:

```bash
FROM_VERSION=5.8.0 scripts/upgrade-check.sh --list
```

From 5.9.0 the list is the 6.0.0 files and their rollback files, and so it is from 5.10.0.
`--list` builds nothing and starts nothing.

## Going back to 5.9

With 6.0 stopped, run the 6.0.0 rollback files newest first, in the order `--list` prints
them, then remove their rows with `db-migrate --forget <owner>/6.0.0/<name>` from the 6.0 image,
where the owner is `core` for core's files and `Import` for the Import module's two files
([migrations.md](migrations.md#rolling-back)). The two rollup files, the workflow log file and the two solution package files (the record and the installed file) leave their tables in place,
since 5.9 never reads them, the index file drops the `createdAt` index, the search text index file drops its
index, the schedule index file drops its index, the slug key file drops its
column and index, the list columns file drops
its four columns and index, the list counts file drops its table and triggers, and the Import files drop
the table of kept sheets and the files in it, and the table of background import jobs.
The list columns file drops the search objects too, and so does `rollback-content-search.sql`,
which `--list` prints as well and which has no row to forget. Run `rollback-content-list-counts.sql`, then
both `rollback-content-slug-key.sql` and `rollback-content-list-columns.sql`, in that order, before 5.9 starts,
since `content-list-columns.sql` adds the slug key too and one file alone leaves columns behind.
`core/6.0.0/content-list-vacuum` has no rollback file, and its row is removed too. CI proves that 5.9.0
boots again after those files and reads every seeded record against a database the 6.0 build has
used, connecting as the database owner on both sides. It does not prove the way back after the app role job has run,
because the job changes object ownership and the check does not run it. After that job, the sure
way back is the restore from the backup you took first.

A tenant that 6.0 saved is stored with `Status` and without `IsActive`. 5.9 reads `Status`, so it
reads that tenant correctly. A release before 5.0 reads only the flag, takes the missing one as true,
and would serve a suspended or archived tenant, so do not go back below 5.9. The headers of
`migrations/5.0.0/tenant-status.sql` and its rollback say `IsActive` stays in every document, which
stops being true once 6.0 has saved a tenant.

## Code that stops compiling

The members below were marked `[Obsolete]` with "removal planned for barakoCMS 6.0" in 5.x and
are gone in 6.0. Each line says what to move to. The groups follow the two issues that remove
them: [#1383](https://github.com/BaryoDev/barakoCMS/issues/1383) for the members that name a
Marten type and [#1384](https://github.com/BaryoDev/barakoCMS/issues/1384) for the rest.

### Module contract, no Marten types (#1383)

The module contract is version 2. `ModuleContract.Version` and `ModuleContract.MinimumSupported`
are both 2, so a module that declares contract version 1 is refused at start, by name, with a
message that lists what was removed. A module that declares no `ContractVersion` is refused the same
way when its assembly references `BarakoCMS.Abstractions` below 6.0.0, which is every module built
for 5.x. A module built before the contract package existed is refused only if it overrides
`ConfigureMarten(StoreOptions)` or the session `SeedAsync`, since those would never be called.
Rebuild it against the 6.0 `BarakoCMS.Abstractions` package and add
`public int ContractVersion => ModuleContract.Version;`.

A library that cannot load at all is not refused, because discovery skips it first: a hook with only
`OnBeforeSaveAsync`, or an explicit `ConfigureMarten`, is a type the 6.0 contract cannot load. The
host logs one warning for the assembly. It says the assembly was built against an older module
contract and has to be rebuilt, and links this page. The module is left out, and the host stops only
if `BarakoCMS:Modules:Enabled` names it.

No public member of `IBarakoModule`, `IContentLifecycleHook`, `IContentHookContext`,
`IModuleSeedContext` or `CapabilityDefaults` names a Marten type now.
`ModuleContractArchitectureTests` holds that.

**`IBarakoModule.ConfigureMarten(StoreOptions)`.** Removed. The host no longer calls it or warns
about it. Register your own document types through `ConfigureSchema`:

```diff
- public void ConfigureMarten(StoreOptions options)
+ public void ConfigureSchema(IModuleSchema schema)
  {
-     options.Schema.For<Note>().Index(x => x.Title);
+     schema.For<Note>().Index(x => x.Title);
  }
```

A module that used `ConfigureMarten` to change a core document, tenancy or the event store has no
replacement: `ConfigureSchema` refuses a type from an assembly the module did not declare.

**`IBarakoModule.SeedAsync(IDocumentSession, IServiceProvider, CancellationToken)` and
`ModuleSeedContexts.Over`.** Removed. Override the context form. The context reads and writes
through barakoCMS types, and the host commits it once the seed returns:

```diff
- public async Task SeedAsync(IDocumentSession session, IServiceProvider services, CancellationToken ct)
+ public async Task SeedAsync(IModuleSeedContext context, CancellationToken ct)
  {
-     if (!await session.Query<ContentTypeDefinition>().AnyAsync(t => t.Name == "note", ct))
-         session.Store(new ContentTypeDefinition { Name = "note", /* ... */ });
+     await context.EnsureContentTypeAsync(new ContentTypeDefinition { Name = "note", /* ... */ }, ct);
+     await context.EnsureRoleAsync(NoteEditorId, "Note editor", "Edits notes", ct);
  }
```

`IModuleSeedContext.Services` is the module's scope, and `Reader` and `Writer` read and write
content. A seed that stored its own documents on the session has no direct replacement yet, and
that stays the module's to raise.

The first-party modules and `BarakoCMS.Testing` do not carry the old forwarder any more:
`AiModule`, `DiagnosticsModule`, `FeatureFlagsModule`, `FilesModule`, `ImportModule`,
`PagesModule`, `PortabilityModule` and `FixtureModule`. A host is not affected, since it has
called the context overload since 5.2.0.

**`CapabilityDefaults.GrantAsync(IDocumentSession, ...)` and `ModuleCapabilities`.** Removed.
`ModuleCapabilities` had one member, `GrantAsync(session, roleNames, capabilities)`, and the type is
gone with it. Declare the defaults once and grant from the seed context:

```diff
- await ModuleCapabilities.GrantAsync(session, ["Admin"], [ReadNotes], ct);
+ await CapabilityDefaults.For(ReadNotes).GrantedTo(SystemRoles.Admin).GrantAsync(context, ct);
```

A role is found by its seeded id first, so a renamed role keeps its defaults. To test a seed's
grants, see the note on `InMemoryModuleSeedContext` below.

**`IContentLifecycleHook.OnBeforeSaveAsync` and `ContentLifecycleContext.Session`.** Removed.
`BeforeSaveAsync(IContentHookContext, CancellationToken)` is the one hook member and has no default
body: a hook that only has the old member fails to compile, and a compiled one fails to load,
instead of running as a hook that checks nothing.

```diff
- public Task<IReadOnlyList<string>> OnBeforeSaveAsync(ContentLifecycleContext context, CancellationToken ct)
+ public async Task<IReadOnlyList<string>> BeforeSaveAsync(IContentHookContext context, CancellationToken ct)
  {
-     var taken = await context.Session.Query<Content>().AnyAsync(c => c.ContentType == "note", ct);
+     await context.LockAsync("notes:title", ct);
+     var taken = (await context.Reader.ListAsync("note", 0, 1, ct)).Any();
      ...
  }
```

Read other entries with `context.Reader`. Take a lock with `LockAsync`, load your own documents
with `LoadAsync<T>` and store them with `Store<T>` (all added in 5.9.0). `ContentLifecycleContext`
has no public constructor now, so a unit test of a hook passes its own `IContentHookContext`.
`BarakoCMS.Testing` has one, `InMemoryContentHookContext`, and `InMemoryModuleSeedContext` for a
`SeedAsync` (see [below](#testing-a-hook-or-a-seed-without-a-host)).
`ParentReferenceHook.OnBeforeSaveAsync` is removed the same way: call `BeforeSaveAsync`, or
`CheckAsync` for a walk under another entry id. `PageTreeHook.OnBeforeSaveAsync` is gone too.

A module that builds on the contract package alone also needs `[assembly: BarakoModuleAssembly]`
(`barakoCMS.Modules`). 5.9.0 still scanned a library without it and logged a warning naming it;
6.0 does not scan it, so none of its modules is registered
([#1402](https://github.com/BaryoDev/barakoCMS/issues/1402)). The startup log names each skipped
library in one warning and says to add the attribute, and none of its endpoints are mapped. When
`BarakoCMS:Modules:Enabled` names a module in such a library, startup refuses, naming the library,
until the attribute is added. A library that references `BarakoCMS` is scanned with or without it. A host that cannot rebuild the library can add its module by hand with
`modules.Add(new TheModule())`.

### Testing a hook or a seed without a host

`ContentLifecycleContext` and the seed context are built by the host, so a module cannot construct
them in a unit test. `BarakoCMS.Testing` has an in-memory version of each, in
`BarakoCMS.Testing.Doubles`:

```csharp
var context = new InMemoryContentHookContext("note") { Data = new() { ["Title"] = "Draft" } };
context.Reader.Add("note", new() { ["Title"] = "Draft" });

var errors = await new NoteHook().BeforeSaveAsync(context, ct);

errors.Should().ContainSingle();
```

`InMemoryContentHookContext` holds what the hook is told. Set `Data`, `EntryId`, `Existing` and
`IsCreate` to say which write it is, and add the entries the hook reads to `Reader`.
`LockAsync` records its key in `Locks` and does not wait, and `Store` and `LoadAsync` keep documents
in memory. `InMemoryModuleSeedContext` is the same for `SeedAsync`: it keeps the content types, roles
and content the seed adds, and answers false from `EnsureContentTypeAsync` and `EnsureRoleAsync`
when the seed runs a second time, so idempotence is one assertion. `CapabilityDefaults.GrantAsync`
needs the host's seed context and throws `NotSupportedException` on `InMemoryModuleSeedContext`, so
test a seed's grants with `BarakoTestHost`. Neither takes a database or a container. A write that has to be serialised against another one, or a seed that has to commit, is
still a test for `BarakoTestHost`.

### Events, content and workflows (#1384)

Removed in the code now: the event constructors, the `Apply` overloads, the `IContentWriter`
members, `IWorkflowAction.ExecuteAsync`, `IWorkflowEngine` and the `ValidateAsync` overload without
`existing`.

A caller of a removed member fails to compile. A module compiled against 5.x that makes such a
call throws `MissingMethodException` when the method that makes it first runs, before the first
line of that method, and the message names the member (`Method not found: 'Void
barakoCMS.Events.ContentCreated..ctor(...)'`). The call alone does not stop the module loading,
unless the module declares contract version 1, which the module contract move above refuses at
load.

- The seven content event constructors without `OccurredAt` (`ContentCreated`, `ContentUpdated`,
  `ContentStatusChanged`, `ContentScheduled`, `ContentSensitivityChanged`, `ContentTransitioned`
  and `ContentFieldSensitivityChanged`): pass `OccurredAt`, so a rebuild reproduces the timestamps.
  `DateTime.UtcNow` is what the removed constructors filled in. Events already stored are not
  touched. A row written by any earlier version rebuilds to the same event and the same document
  timestamps: a row from before 4.0 has no stamp and reads as `default`, so a rebuild takes the
  store's time for it, and a row from 4.0 or later reads its stored stamp.
- `Content.Apply(ContentCreated)`, `Apply(ContentUpdated)` and `Apply(ContentStatusChanged)`:
  call the overloads that take a `DateTime`. A rebuild never used the removed ones.
- `IContentWriter.Create` and `Append`, and `ContentWriter.Create` and `Append`: call
  `CreateAsync` and `AppendAsync`. The removed ones could not read the content type's sourcing
  policy and did not apply its uniqueness rules. The async members do both, so they can throw
  `ContentUniquenessException`, refuse a write while a field change runs on the type, issue token
  values, and for an event-sourced type rebuild the document from the stream. A `Content` the
  caller loaded before the call can come back overwritten in place with that state.
- `IContentWriter.CreateAsync` and `AppendAsync(Content, object, CancellationToken)` have no
  default now, because the default called the removed members. A class that implements
  `IContentWriter` has to implement both. One built against 5.x that relied on a default no longer
  loads: the type fails with a `TypeLoadException` that names `CreateAsync` or `AppendAsync`, so
  the host skips the module's assembly with a warning that names the assembly, the type and that
  cause, and refuses the module by name if the host lists it as enabled. Core registers the writer
  and a module cannot replace it, so this reaches a module that ships a test double or a
  decorator of its own.
- `IWorkflowAction.ExecuteAsync` (removed): implement `RunAsync(parameters, content, ct)`, which
  returns a `WorkflowActionResult`. `RunAsync(parameters, content, ct)` no longer has a default, so
  an action without it does not compile, including one that has `ExecuteAsync` and only the
  `RunAsync(WorkflowContext, ct)` overload, which was legal in 5.x. One already built that way
  fails to load with a `TypeLoadException` that names `RunAsync`: the host skips the module's
  assembly with a warning that names the assembly, the action type and that cause, and refuses the
  module by name if the host lists it as enabled. When the action type is in another assembly than
  the module, the host stops at startup when the module adds it, naming the module, the type and
  the cause. A public `ExecuteAsync` method beside `RunAsync(parameters, content, ct)` is only an
  extra method and loads. An explicit `Task IWorkflowAction.ExecuteAsync(...)` does not, and the
  message names `ExecuteAsync`. Move the action to `RunAsync` and rebuild it against this release.
- `IWorkflowEngine` (removed), with the internal `WorkflowEngine` behind it: register a trigger and
  fire it through `IWorkflowTriggers`. Nothing in the host called it. Stored workflows and runs are
  unchanged.
- The `ValidateAsync` overload without `existing` on `IContentValidatorService` (removed): pass
  `existing`, the entry being changed, or null on a create. Source that wrote
  `ValidateAsync(type, data)` still compiles, because the overload with `existing` defaults it to
  null, and it still means create. Pass the entry on an update, or the singleton cap reads the
  update as a second entry. The removed overload was a default method, so a class that implements the
  interface does not need to change, unless it implemented the two argument overload explicitly.
  A compiled module that calls the two argument form, such as `BarakoCMS.Import` 4.0.0, gets a
  `MissingMethodException`, which is why the contract version move above refuses it at load. That version overrides the session form of `SeedAsync`, which the
  host refuses by name.

### Tenant, roles, files and middleware (#1384)

Removed in the code now: `SystemRoles.HRRoleId`, `DataSeeder.HRRoleId`, `PerformanceMiddleware`,
`DeliveryCache.PurgeTags`, the portability routes (#1501), `Tenant.IsActive`, the `LegacyRoles`
fields, `ImageSharpResizer` and the old `ImageVariants` constructor.

- `Tenant.IsActive` (removed): read and set `Tenant.Status`. A tenant stored by 4.x has the flag and
  no `Status`. When such a document is loaded, a flag of false makes the tenant Suspended, so a
  tenant an earlier release switched off stays off with no step run first. Each time
  `ApplyMartenSchemaAsync` runs it also writes the `Status` those documents lack, and a host that
  never applies the schema reads them correctly but does not rewrite them. The routes keep
  `isActive`.
- `Tenant.LogoUrl`, `About`, `Location`, `LocationUrl`, `SocialHandle`, `Email`, `ContactUrl` and
  `Branding` (not removed, now planned for 7.0): they stay through 6.x, because a tenant with no
  published site entry holds its profile only on its own document,
  `GET /api/tenants/{handle}/public` still answers from there, and `branding` is still in the
  tenant responses. They stay marked `[Obsolete]`, and the message names 7.0. Read the field of the
  same name on the tenant's site entry. A migration that moves the values onto the site entry will
  ship before they go. A stored tenant that carries them loads.
- `SystemRoles.HRRoleId` and `DataSeeder.HRRoleId` (removed): the demo HR role and its id stay, and
  stored data is unchanged. Use `DemoHrRoleId` inside core, or the id
  `00000000-0000-0000-0000-000000000003` in a module.
- The static `LegacyRoles` field in `AiCapabilities`, `DiagnosticsCapabilities`,
  `FeatureFlagCapabilities`, `FileCapabilities`, `ImportCapabilities` and `PortabilityCapabilities`
  (removed): a caller outside the module that read it builds the list itself with
  `SystemRoles.LegacyNames(SystemRoles.Admin)`, which gives `Admin` then `SuperAdmin`, the list
  the field held. The module's own gates are unchanged, since they read the list from the
  module's capability defaults.
- Files: `ImageSharpResizer` (removed): use `SkiaImageResizer`, which it wrapped. The
  `ImageVariants` constructor that took an `IFileStorage` (removed): pass a `FileStorageResolver`,
  so a read follows the provider each file records.
- Portability: `GET /api/portability/export` and `POST /api/portability/import`, with
  `PortabilityBundle` and `ImportRequest`, are removed, and `ContentRecord` and `ImportReport` are
  no longer public. Use
  `GET /api/config/export` and `POST /api/config/plan` and `/api/config/apply`, which carry the
  `contentTypes` and `contents` sections in one document. See
  [Exporting and importing content](#exporting-and-importing-content).
- `PerformanceMiddleware` (removed): remove it from a pipeline you built by hand. Nothing in the host
  uses it.
- `DeliveryCache.PurgeTags` (removed): remove the call. Purge on publish computes its tags with
  `DeliveryTagSet.ForCommitAsync`.
- The `/api/schemas` alias of `GET /api/content-types` (removed): the alias is removed in 6.0 and
  `GET /api/schemas` answers 404. Call `/api/content-types`.

### Constructors removed from core services

Merged in [#1418](https://github.com/BaryoDev/barakoCMS/pull/1418). Each service now has one public
constructor, and the dependencies a host does not always register default to null on it. Call the
one named after each signature:

- `ContentWriter(session, policy)`, `(session, policy, configuration)` and
  `(session, policy, configuration, batch)`: call
  `ContentWriter(session, policy, configuration, batch = null, logger = null)`.
- `ContentValidatorService(session)` and `(session, files)`: call
  `ContentValidatorService(session, files = null, dataSources = null)`.
- `OtpService(session, email, config, logger)`: call
  `OtpService(session, email, config, logger, mail = null)`.
- `TemplateVariableExtractor(session)`: call
  `TemplateVariableExtractor(session, permissions, sensitivity, configuration)`, with null for what
  you do not have.
- `WorkflowSchemaValidator(pluginRegistry, session)` and `(pluginRegistry, session, configuration)`:
  resolve `IWorkflowSchemaValidator`. The only constructor left is internal.
- `TenantSessionFactory(store, tenant)`: call `TenantSessionFactory(store, tenant, batch = null)`.
- `TenantDomainMap(entries)` and `(entries, activeSlugs)`: call
  `TenantDomainMap(entries, activeSlugs, paused)`, with `[]` for what you do not have.
- `SmtpEmailService(options, settings)`, `(options, settings, logger)` and the four argument
  public form: call `SmtpEmailService(options, settings, logger = null, tenantSettings = null)`.
  `BarakoCMS.Email.Smtp` goes to 5.0.0 for this.

Two more constructor changes came with the signing key and metrics work:

- `TokenIssuer` takes an `IJwtMinter` as its last parameter, and the three argument
  constructor is removed. `MfaService` takes an `IJwtMinter` as a new last parameter.
  `MfaChallengeToken.Create`, `StepUpToken.Create`, `PreviewToken.Create` and `ViewerToken.Create`
  take an `IJwtMinter` first. Code that called `JwtBearer.CreateToken` itself injects `IJwtMinter`
  and calls `Mint(audience, expiresAt, claims)`
  ([#1412](https://github.com/BaryoDev/barakoCMS/pull/1412)). `AddBarakoCMS` registers it and it
  reads `JWT:Key` from the host's own configuration.
- `AuthMailQueue(IServiceScopeFactory, ILogger<AuthMailQueue>)` and the `ScheduledContentService`
  constructors without an `IMetricFactory` are removed. Both take a trailing `IMetricFactory`, so a
  host that builds them by hand passes its own. `WorkflowMetrics`, `JobMetrics`,
  `ApiKeyRefusals`, the auth mail drop count and the projection lag gauge are no longer static. A
  test that builds a host itself can call `ServiceCollectionExtensions.UseIsolatedMetricsRegistry()`
  ([#1414](https://github.com/BaryoDev/barakoCMS/pull/1414)).

### BarakoCMS.Accounting is removed

([#1377](https://github.com/BaryoDev/barakoCMS/pull/1377)) The package, its endpoints under
`/api/accounting`, the capabilities `view_ledger` and `post_journal_entries`, and the
`Accountant` role seeding are gone. Remove the package reference and `Accounting` from
`BarakoCMS:Modules:Enabled`, since the host refuses to start on a module name it does not know.
`INumberAllocator` stays in core, and so does the `accounting.je` counter row, which core no longer
reads or writes. `NumberAllocators` is removed. Existing roles keep the two capabilities they
hold. They are unknown capabilities now, refused on a role update only when
`Roles:RefuseUnknownCapabilities` is on.

Nothing in core drops the tables. To drop them, take a backup and run
`migrations/removed/drop/accounting.sql`, which drops the four `mt_doc_accounting_*` tables and
deletes the `Accounting` ledger rows from `barako_migrations`. Every row in them is lost. Accounts
and journal entries stored as content entries stay in the content tables. The file header gives
the `psql` command.

### Test hosts

`BarakoTestHost` defaults `AllowedHosts` to `localhost;127.0.0.1`, and a host run as Production
needs `Database:AllowSuperuser` against a superuser container (both above). A custom test host
that reads the signing key reads it from its own configuration
([#1419](https://github.com/BaryoDev/barakoCMS/pull/1419)): MFA challenge, step-up, preview and
viewer tokens validate with the same key bytes they are signed with, so a `JWT:Key` holding a
character outside ASCII now works. Startup logs a warning for one and does not refuse it.

## What CI does not seed

The check seeds through the 5.9 API, so it cannot write what the host writes itself, or what
needs setup outside the API:

- Rows the host writes: refresh and revoked tokens, number counters, the outbox, pending builds,
  pending CDN purges and idempotency records.
- Data of the modules, which the check does not write to.
- The default tenant's CDN purge settings, which are host configuration. A second tenant carries
  them in the check instead.

`db-assert` still checks the schema for a database that holds them, and no migration touches their
rows.
