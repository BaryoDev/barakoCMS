# Deploying barakoCMS on a VM

One `docker compose up -d` on a clean machine, using the images the release workflow publishes.
Nothing is compiled on the target host.

Not running a VM? App Service, Fargate and Cloud Run are covered in
[deploy-on-a-managed-platform.md](deploy-on-a-managed-platform.md).

There is one production compose file, `docker-compose.prod.yml`. The other compose files in this
repository are for other jobs and say so in their headers:

| File | What it is for |
| --- | --- |
| `docker-compose.prod.yml` | Production. Published images, Caddy and TLS, required secrets, nightly backup. Ships in the release's production bundle. |
| `docker-compose.yml` | Local development. Builds from source, dev defaults. |
| `docker-compose.hub.yml` | Local try-out of the published images. No TLS, localhost only. Runs the role job and connects as the app role. Needs `JWT_SECRET`, `DB_PASSWORD` and `DB_APP_PASSWORD` set (`openssl rand -base64 48`). |
| `quickstart/docker-compose.yml` | Quickstart, and the worked example of every module's settings. Bring your own proxy. |

## What you need

- A machine with Docker and the Compose plugin, version 2.16.0 or later (`docker compose version`).
  The bundle's compose file puts a variable in its top-level `name:`, and the plugin reads one there
  from 2.16.0 (compose-go 1.9.0). An older plugin does not.
- A DNS A record for the API pointing at it. It must resolve before you start the stack, because
  Caddy requests a certificate on first boot and Let's Encrypt validates over HTTP.
- Ports 80 and 443 reachable from the internet.
- `curl` and `sha256sum` (or `shasum -a 256`), to fetch the release's bundle and check it. No
  checkout of this repository, no .NET SDK and no Node.

## Deploy

Each release attaches `barako-cms-prod-<version>.tar.gz` and a `SHA256SUMS` file for it. The
archive holds `docker-compose.prod.yml`, `docker-compose.secrets.yml`, `Caddyfile`,
`.env.prod.example` and the two scripts the compose file mounts, `scripts/backup-cron.sh` and
`scripts/db-app-role.sql`. Its compose file and its `.env.prod.example` already name that release
in `BARAKO_TAG`, so the files and the image cannot drift.

```bash
VERSION=6.0.0   # the release you are deploying, without the v
BASE=https://github.com/BaryoDev/barakoCMS/releases/download/v$VERSION
curl -fsSLO $BASE/barako-cms-prod-$VERSION.tar.gz
curl -fsSLO $BASE/SHA256SUMS
sha256sum -c SHA256SUMS            # on macOS: shasum -a 256 -c SHA256SUMS
tar -xzpf barako-cms-prod-$VERSION.tar.gz
cd barako-cms-prod-$VERSION
cp .env.prod.example .env
$EDITOR .env
docker compose -f docker-compose.prod.yml up -d
```

Stop if the check does not print `OK`. The sum is published beside the archive, so it catches a
damaged or partial download. It does not replace verifying the image, below.

Extract with `-p`: under a strict umask (027 or 077) tar would otherwise drop the archive's 0644
modes, and the role job reads the mounted `scripts/db-app-role.sql` as another user (70:70).

The bundle's `.env.prod.example` sets `COMPOSE_PROJECT_NAME=barako-cms`. Compose names the data
volumes after the project, which defaults to the directory, and each release unpacks into a
directory named for its version, so keep that line in `.env`. The bundle's compose file requires
it in a top-level `name:` line, so an `.env` without it stops compose with a message that names
the variable, before anything starts.

The archive is built by `scripts/build-prod-bundle.sh`, and CI starts `postgres`, `app`, `db-backup`
and `caddy` from an unpacked copy in an empty directory (`scripts/prod-bundle-check.sh`), so a file
the compose file mounts and the bundle lacks fails the pull request that caused it. The check uses
`api.localhost` as the domain, so Caddy signs its certificate with its own local CA and proves that
HTTPS reaches the API, strips the `Server` and `Via` headers and redirects plain HTTP. A real
Let's Encrypt issue for your domain is not covered.

The helper scripts this page names beyond the bundle (`check-compose-hardening.sh`,
`verify-image-signature.sh`, `check-image-platforms.sh`, `restore-db.sh`) are not in it. They check
or repair a stack and do not run in it. Take them from the repository at the same tag, on this
machine or any other:

```bash
mkdir -p scripts
curl -fsSL -o scripts/verify-image-signature.sh \
  https://raw.githubusercontent.com/BaryoDev/barakoCMS/v$VERSION/scripts/verify-image-signature.sh
```

None of them sources another file. Save one into the bundle directory under `scripts/` and run it
from the bundle directory, which is where `restore-db.sh` looks for `docker-compose.prod.yml`.

`.env.prod.example` lists every variable with the command that generates it. The required ones have
no default, so the stack refuses to start rather than booting on a placeholder:

- `DOMAIN_API`, `ACME_EMAIL`
- `FRONTEND_ORIGINS`, the origins of the console and of the site you are about to build
- `BARAKO_TAG`, a published version, not `latest`. The bundle's `.env.prod.example` and compose
  file already carry the release's version; change it only to deploy a different release.
- `DB_PASSWORD`, `DB_APP_PASSWORD`, `JWT_KEY` (32 characters or more), `ADMIN_PASSWORD`

The API refuses to start outside Development on any example secret this repository prints: the
compose dev key, the keys in the quickstart and the docs, and the database passwords `postgres`,
`change-me-to-a-strong-password` and the like. The message names the setting, never the value.

Every service in `docker-compose.prod.yml` runs with a read-only root file system, all Linux
capabilities dropped (Caddy adds back the one that binds ports 80 and 443, Postgres the five its
entrypoint needs) and `no-new-privileges`. The API runs as a non-root user. Each service has a memory
and a process cap, set from `.env` with generous defaults, listed at the end of `.env.prod.example`.
Raise `API_MEM_LIMIT` before a large import. `scripts/check-compose-hardening.sh` fails CI when a
service in any shipped compose file loses one of these.

Compose cannot refuse a limit set to `0` or `-1`, and either one removes the cap. Check your own
values before `docker compose up`:

```bash
bash scripts/check-compose-hardening.sh --env-file .env docker-compose.prod.yml
```

It resolves the file with your `.env` and fails on a missing or non-positive memory, process or
tmpfs limit.

The API container has no shell or curl, so its health check is the binary itself:
`docker compose exec app dotnet barakoCMS.dll --health-probe /health/ready` exits 0 on a 2xx and 1
otherwise, and without a path it asks `/health/live`.

A missing one fails immediately and names itself:

```console
$ docker compose -f docker-compose.prod.yml config
error while interpolating services.app.environment.[]: required variable JWT_KEY is missing a value: set JWT_KEY in .env to at least 32 random characters
$ echo $?
1
```

`config` is worth running before `up` for exactly this: it resolves every variable and exits
non-zero on the first one you have not set.

If the API or compose refuses to start for any other reason, [troubleshooting.md](troubleshooting.md)
has one entry per message, including a port already in use and a certificate requested before the
DNS record resolves.

## Verify the image

Release images are signed with cosign (keyless, from this repository's workflow) and carry a build
provenance attestation. Verify the image before you run it. You need `cosign` 3 or later (the images are signed with cosign 3, and the commands below use cosign 3's defaults, which cosign 2 does not share), `docker` and `jq`.

```bash
bash scripts/verify-image-signature.sh ghcr.io/baryodev/barako-cms:$BARAKO_TAG
bash scripts/verify-image-signature.sh ghcr.io/baryodev/barako-cms-decaf:$BARAKO_TAG
```

It resolves the tag to a digest, checks the signature and the provenance against the `release.yml`
workflow on `master` in `BaryoDev/barakoCMS`, and exits non-zero if either fails. Do not run an
image that fails. To run exactly what was verified, pin the digest it prints in the compose file.

The same check by hand:

```bash
cosign verify \
  --certificate-identity-regexp '^https://github\.com/BaryoDev/barakoCMS/\.github/workflows/release\.yml@refs/heads/master$' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  ghcr.io/baryodev/barako-cms@sha256:<digest>
```

What is signed, all with provenance: the release `:VERSION` and `:latest` tags of `barako-cms` and
`barako-cms-decaf`, and the `:master` and `:master-<sha>` tags of `barako-cms`. The `:master` tags are
signed by `publish-master-image.yml`, so verify them with
`VERIFY_WORKFLOW=publish-master-image.yml bash scripts/verify-image-signature.sh ghcr.io/baryodev/barako-cms:master`.

What is not signed: the playground and dev images, the per-architecture tags, the Docker Hub mirror
(`arnelirobles/*`), and any image published before signing was added. For a mirror image, get its
digest and verify that same digest against `ghcr.io/baryodev/<image>@<digest>`.

## Check it came up

```bash
docker compose -f docker-compose.prod.yml ps
curl -o /dev/null -w '%{http_code}\n' https://$DOMAIN_API/api/content-types   # 401, the endpoint is role gated
```

A 401 means routing and TLS work and the endpoint still checks its role. A 404 means Caddy is not
routing. A 200 would mean the role check is gone.

Sign in with `ADMIN_USER` and `ADMIN_PASSWORD`, from Swagger at `https://$DOMAIN_API/swagger` if you
set `Swagger__Enabled=true` on the `app` service, or from the console. The console is
[barakoBrew](https://github.com/BaryoDev/barakoBrew): deploy it from its own repository, point it at
`https://$DOMAIN_API`, and put its origin in `FRONTEND_ORIGINS`.

## Watching workflows

Workflow actions run in the background, so a runner that has stopped changes nothing a request can
see. The API publishes when the runner last completed a pass, how many runs are due and how old the
oldest is, and how each action attempt ended, on `/metrics`. Set `Metrics__ScrapeKey` on the `app`
service to switch the endpoint on, and see "Watching the runner" in `docs/workflow-runs.md` for the
metric names, what each alert fires on, and the forms for more than one node. On a single VM, the
four to start with:

```
time() - barakocms_workflow_runner_last_pass_timestamp_seconds > 600
absent(barakocms_workflow_runner_last_pass_timestamp_seconds)
barakocms_workflow_oldest_due_run_age_seconds > 900
  and on (instance) (time() - barakocms_workflow_backlog_measured_timestamp_seconds < 120)
absent(barakocms_workflow_backlog_measured_timestamp_seconds)
```

In order: the runner has not completed a pass in ten minutes, it has never completed one, work has
been due for fifteen minutes on a measurement that is fresh, and the backlog has never been
measured. The first says nothing on a runner that never completed a pass, and the third says
nothing while the backlog was never measured, which is why each has its `absent` after it. The backlog is
measured every 30 seconds by default (`Workflows__BacklogIntervalSeconds`, 0 switches it off, and
the last two alerts go with it).

## The summary a console reads

`GET /api/monitoring/metrics` (capability `view_monitoring`) is a small JSON summary for a console,
not a replacement for `/metrics`. Besides the totals since the process started it carries:

- `startedAt` and `uptimeSeconds`: when this process started and how long it has run.
- `last24Hours`: `requests`, `errors`, `errorRate` and `averageResponseTime` over the trailing day,
  kept per minute, plus `p95ResponseTime` and `cacheHitRate` with its count `cacheHits`.

`p95ResponseTime` is the upper bound of the histogram bucket the 95th percentile falls in (1, 2, 5,
10, 15, 20, 30, 40, 50, 75, 100, 150, 200, 300, 500, 750 ms and up to 10 s), so it can overstate by
one bucket (a response slower than 10 s reads as 10 s). A cache hit is a `304 Not Modified` to a
client holding the current ETag, or a response the output cache served without running the
endpoint, counted against every successful GET and HEAD other than the health probes and
`/metrics`. Each instance counts its own requests, and a restart starts the window again.

## Pointing a frontend at it

Your own frontend calls the delivery API directly:

```http
GET https://api.example.com/api/public/{contentType}
```

Two switches decide whether a content type is served there. The type has to be opted in, and each
field has to be marked Public. Both are set on the content type, from barakoBrew or
`POST /api/content-types`. A type that is not
opted in returns 404, and a field that is not Public is absent from the response rather than empty.

The browser origin calling that API must be in `FRONTEND_ORIGINS`. If it is not, the request fails
CORS in the browser and looks like the API is down.
`FRONTEND_ORIGINS` becomes `CORS__AllowedOrigins` on the `app` service, and
`BarakoCMS.Tests/CorsTests.cs` pins what a listed and an unlisted origin get back from a preflight.

## A client's own domain, with no config edit

A tenant's domains are data (`PUT /api/tenants/{handle}` with `domains`, see
[delivering-a-client-project.md](delivering-a-client-project.md#custom-domains)). Two opt-in pieces
let a domain added there work in a browser without touching `FRONTEND_ORIGINS` or a `Caddyfile`.

A deployment that serves more than one client sets `Tenancy__Mode=Multi` on the `app` service. A
request or sign in that resolves to no registered tenant is then refused instead of served from
`default`, and every client, the first one included, is a registered tenant. See
[multi-tenancy.md](multi-tenancy.md#multi).

A new domain is pending, and a pending domain routes nowhere: CORS, TLS and sign in all treat it as an
unknown host. Point the domain's DNS at the deployment, then call
`POST /api/tenants/{handle}/domains/{domain}/verify` until it answers `Verified`. The records it checks
are in [multi-tenancy.md](multi-tenancy.md#verifying-a-domain). Until it passes, nothing below applies
to the domain.

The domain must also be in `ALLOWED_HOSTS` (the compose file sets
`AllowedHosts=${ALLOWED_HOSTS:-${DOMAIN_API};app}`), or a request on it is refused with 400 before
tenant resolution runs. See [multi-tenancy.md](multi-tenancy.md#verifying-a-domain) on host filtering.

**CORS.** Set `CORS__AllowTenantDomains=true` on the `app` service. The API then also allows an
origin that is exactly `https://` plus a domain an active tenant holds, or its `www.` form. These
are refused: `http`, any port, a path, user info, a wildcard, an IP literal, `null`, and any other
subdomain of a registered domain. A tenant domain origin never gets
`Access-Control-Allow-Credentials`, so a page there cannot use a visitor's refresh cookie; an origin
that needs credentials goes in `FRONTEND_ORIGINS`, and a listed origin keeps them. With the setting
on, every response that gets past the rate limiter and tenant resolution carries `Vary: Origin`,
whether or not the request had an `Origin`, so a shared cache does not hand a response fetched by a
renderer to a browser on a tenant domain. A 429, or a Multi-mode 404 for an unknown tenant, does not
carry it. Any value but `true` leaves the setting off.

Only a platform administrator (`manage_tenants`) can write a tenant's domains, so this does not let
a tenant administrator add an origin. The domain map is cached: a change applies on the next request
on the instance that saved it and within `Multitenancy:CacheDuration` (five minutes by default) on
the others. If the map cannot be read, only `FRONTEND_ORIGINS` is allowed.

**TLS.** `GET /api/tenants/tls-ask?domain={host}` answers 200 for a domain an active tenant holds
(or its `www.` form) and 404 for anything else, naming no tenant. It is Caddy's on-demand TLS `ask`
endpoint. It is anonymous and answers in Multi mode without a tenant.

It is limited by the name asked about, not by the caller, because Caddy asks every question from its
own address. The `tls-ask` policy (fixed) spreads names over 4096 buckets by a hash seeded per
process and allows 60 questions a minute per bucket, and the route is left out of the global per-IP
limit. A flood of made-up server names then lands in thousands of buckets and leaves a real name's
bucket nearly empty, and the limiter never holds more than 4096 partitions. What remains: asking
about one real name more than 60 times a minute, or about names found by probing to share its
bucket, holds that name's answers at 429 (which Caddy reads as no) while it lasts.

barakoPress ships the site proxy for client domains. Its `compose.yml` and `Caddyfile` serve any
verified client domain with no edit, and its `compose.seed.yml` loads a seed file for an apex or
`www.` domain that cannot verify through DNS. See
[Serving a second client on its own domain](https://github.com/BaryoDev/barakoPress/blob/master/docs/deploying.md#serving-a-second-client-on-its-own-domain)
in its deploy guide. Its `client-domain` CI job brings up those shipped files and checks that two
tenants on their own domains each get their own pages over TLS, and that a name no tenant holds
gets no certificate. The shipped `Caddyfile` here serves only `{$DOMAIN_API}` and stays as it is.

For a proxy of your own beside this compose file, these are the lines that matter, taken from
barakoPress's `Caddyfile` with this file's service names: the API is `app` here (`api` in
barakoPress), and `press:3000` stands for your site's service. The permission URL uses the service
name, so `app` must be in `AllowedHosts` (the shipped `docker-compose.prod.yml` default lists it
beside `DOMAIN_API`). `strict_sni_host`
answers 421 when a request's `Host` is not the name its TLS session was opened for, so a session
opened for one client's domain cannot be routed as another's.

```caddyfile
{
    email {$ACME_EMAIL}
    on_demand_tls {
        permission http http://app:8080/api/tenants/tls-ask
    }
    servers {
        strict_sni_host
    }
}

https:// {
    tls {
        on_demand
    }
    reverse_proxy press:3000
}
```

`TenantDomainCorsTests`, `TenantDomainCorsPolicyProviderTests`, `TenantDomainLookupTests` and
`TlsAskTests` cover both. `SecondTenantOwnDomainTests` covers sign in, isolation and the TLS check for a
second tenant's own domain in Multi mode: the verify step, a sign in on that domain with no
`X-Tenant`, and only that tenant's entries. It fakes the DNS check and runs with `AllowedHosts` open,
so host filtering and CORS are not part of it.

## Putting a shared cache or CDN in front of it

The shipped production `Caddyfile` is a plain `reverse_proxy` with no cache handler, so a stack
running only that file reaches Postgres on every public read. This section describes what you put in
front of it, not something the stack does for you.

The delivery API (`docs/delivery-api.md`) marks its responses `Cache-Control: public, max-age=60`,
which is an invitation to put a CDN in front of it. Whether that is safe depends on how tenants are
routed (`docs/multi-tenancy.md`), because the response is cacheable per tenant, not globally.

Each read also carries a weak ETag for revalidation and `Surrogate-Key` and `Cache-Tag` headers
whose tags all start with the tenant, so a CDN that purges by tag can drop exactly what an entry
appears in. Most CDNs strip both tag headers before the browser. By default the tag headers stay
under 1024 bytes each, inside a default nginx `proxy_buffer_size`. If you raise
`Delivery:CacheTags:MaxHeaderLength`, both headers grow to that size, so raise `proxy_buffer_size`
to at least twice that plus about 2k, together with `proxy_buffers` and `proxy_busy_buffers_size` (for
16384 bytes: `proxy_buffer_size 64k; proxy_buffers 8 16k; proxy_busy_buffers_size 64k;`), or nginx
answers 502. nginx refuses a larger `proxy_buffer_size` on its own. See "Tags" in `docs/delivery-api.md`. See "Cache classes, validators and tags" in
`docs/delivery-api.md`.

This section is about that cacheable majority. `GET /api/public/events`, the change stream, is not
part of it: it sends `no-store` and must never be cached, for reasons that have nothing to do with
tenancy. See the "Change events" section of `docs/delivery-api.md` for what a proxy in front of it
has to do instead.

**Safe on nearly every CDN's default behaviour, and still worth confirming rather than assuming:**

- a single-tenant deployment, where `X-Tenant` is never sent and every request resolves to the same
  tenant, so there is no second tenant a cache entry could be confused with, and
- a multi-tenant deployment with one hostname per tenant (a subdomain or a custom domain). Keying the
  cache on the full URL, Host included, is near-universal default behaviour, not a law: it is still a
  property of that CDN's own configuration. Confirm it is not running a rule that treats every host on
  the origin as one cache key (most often a wildcard-TLS or single-origin setting, not one aimed at
  caching, but it has the same effect here), which would undo the guarantee this relies on.

**Not safe without configuring the CDN, and `Vary: X-Tenant` alone does not make it safe:**

- a deployment routed by the `X-Tenant` header, where more than one tenant is reachable through the
  same hostname and path, and
- path-based routing where the front end resolves the tenant from the URL handle and forwards it as
  `X-Tenant`, if the path the CDN sees no longer carries that handle (the tenant-distinguishing part
  of the request is only in the header by the time a shared cache looks at it).

On both of those, this API sends `Vary: X-Tenant` so a conforming cache knows the response depends on
it, but `Vary` is a request to the cache, not a guarantee. A CDN that does not honour it, or honours
`Vary` only for a fixed set of headers that does not include `X-Tenant`, or strips the header before
the cache lookup runs, still serves one tenant's response to another. Before putting a shared cache
in front of a header- or path-routed deployment, confirm and configure, for the specific CDN:

- it keys its cache on the `X-Tenant` request header, not on the URL alone (this is usually a
  separate "cache key" setting from "respect origin `Vary`", and the header often has to be named
  explicitly),
- it does not strip, rename or coalesce `X-Tenant` before the cache lookup, and
- `X-Tenant` reaches the origin unchanged on a cache miss, so the value the cache keyed on is the one
  this API actually resolved against.

If the CDN cannot be made to do all three, do not put it in front of that deployment. `max-age=60` is
short enough that skipping the shared cache and letting every request reach the origin is the safer
default.

## Modules

Every module except `BarakoCMS.Kubernetes` ships in the `barako-cms` image and stays off or mocked
until you configure it. To turn
one on, add its variables to the `app` service's `environment:` block.
`quickstart/docker-compose.yml` lists all of them with a note on what each does.

For the lean core instead of the suite, swap `ghcr.io/baryodev/barako-cms` for
`ghcr.io/baryodev/barako-cms-decaf` and reference the module packages you want from your own host.

## Client IPs behind Caddy

Rate limiting and the audit log use the client IP that Caddy puts in `X-Forwarded-For`. The app
believes that header only from Caddy's own address. Caddy and the app share a `proxy` network with a
fixed subnet, Caddy has a fixed address on it, and the app trusts that one address:

| Variable | Default | What it sets |
| --- | --- | --- |
| `PROXY_SUBNET` | `10.87.51.0/28` | the `proxy` network's subnet |
| `PROXY_ADDRESS` | `10.87.51.14` | Caddy's address on it, and the one address the app trusts |
| `TRUSTED_PROXY_NETWORK` | empty | an extra trusted range in CIDR notation, if you need one |

If `10.87.51.0/28` is already used on your host, by another Docker network or by a LAN or VPN route,
set `PROXY_SUBNET` to a free range and `PROXY_ADDRESS` to the last usable address inside it, one
below the broadcast address (`.14` in a `/28`). Set both: with `PROXY_SUBNET` alone Caddy keeps
`10.87.51.14`, outside the new range, and does not start. The app starts before Caddy and Docker
gives it the lowest free address, so a `PROXY_ADDRESS` at the low end of the subnet is already taken
when Caddy starts, and Caddy fails with `Address already in use`. An overlap
with another Docker network fails `up` with `Pool overlaps with other one on this address space`. An
overlap with a host route does not fail anything, it just stops the containers reaching that range,
so check `ip route` before you pick.

`ForwardedHeadersTests` reads these defaults out of the compose file and checks that a request from
Caddy's address has its `X-Forwarded-For` honoured and a request from another container does not.

## Secrets as files

The JWT key, the admin password and the database passwords can live in files instead of `.env`
(Docker secrets, or a Kubernetes secret volume). The API reads a directory of files as configuration:
`BARAKO_SECRETS_DIR`, default `/run/secrets`, blank means the default. A file name is the
configuration key with `__` for the section separator, so `/run/secrets/JWT__Key` is `JWT:Key`. A
missing directory is fine. Both shipped images read the directory. A custom host calls
`builder.Configuration.AddSecretFilesFromEnvironment()` right after `WebApplication.CreateBuilder`,
before anything reads configuration. A file the API cannot read, or a directory it cannot list, stops startup with a message that names
the file or directory and never a content.

Secret files are read after every other source, so a file wins over an environment variable, a
command-line argument and an `appsettings` value for the same key. The startup guards read the same configuration, so an example
key or password in a file is refused outside Development exactly as it is in `.env`. Trailing
carriage returns and line feeds are removed from the value, so `echo key > file` and an editor that
adds a final newline both give the key you typed. A UTF-8 byte order mark is dropped, and an empty file sets an empty value
(for the admin password that means one is generated). Nothing else is trimmed.

To use it with the production stack, add the override with a second `-f` and set
`SECRETS_AS_FILES=true`, in `.env` or the shell. That variable only lets the required `JWT_KEY`,
`ADMIN_PASSWORD` and `DB_APP_PASSWORD` checks in `docker-compose.prod.yml` pass while those are
unset; the override blanks them in the containers. Without the override the variable gives the stack
no secrets, so Postgres will not initialise and the API will refuse to start. Everything else in `.env` still applies.

```bash
mkdir secrets
openssl rand -hex 24 | tr -d '\n' > secrets/jwt_key
openssl rand -hex 24 | tr -d '\n' > secrets/admin_password
openssl rand -hex 24 | tr -d '\n' > secrets/db_password
openssl rand -hex 24 | tr -d '\n' > secrets/db_app_password
printf 'Host=postgres;Database=barako_cms;Username=barako_app;Password=%s' "$(cat secrets/db_app_password)" > secrets/db_connection_string
sudo chown 1654:1654 secrets/*
sudo chmod 0440 secrets/*
SECRETS_AS_FILES=true docker compose -f docker-compose.prod.yml -f docker-compose.secrets.yml up -d
```

The API runs as uid 1654 in a read-only container, so the files are owned by `1654:1654` with mode
`0440`. The owner's password file is mounted into Postgres (as `POSTGRES_PASSWORD_FILE`), the role
job and the backup job, and the app role's password file into the role job, which join group 1654
to read them. `secrets/` is in `.gitignore`.

The API takes its database password inside `ConnectionStrings:DefaultConnection` and has no separate
password key, so the connection string is the secret (`db_connection_string`, mounted as
`ConnectionStrings__DefaultConnection`). It names the app role and that role's password: keep the
password the same as `db_app_password`, which is the one the role job sets, and the user the same as
`DB_APP_USER` if you set that. The database name is the same as `DB_NAME` if you set it. Without the override nothing changes: `docker-compose.prod.yml` declares no
secrets, because compose refuses to start when a declared secret file is missing.

## Database roles

Two roles are in play. The owner (`DB_USER`, default `postgres`, password `DB_PASSWORD`) is a
superuser, because it is the one Postgres is initialised with. The app role (`DB_APP_USER`, default
`barako_app`, password `DB_APP_PASSWORD`) is a login role with no superuser and no `BYPASSRLS`, and
it owns what is in schema `public`. The API connects as the app role, so Postgres binds it to the
row level security policies Marten creates, but only when `Tenancy:DatabaseEnforcement` is on. It is
off by default, and without it the policies do not exist. A superuser is never bound by them. See
[Tenancy at the database](tenancy-at-the-database.md).

Before the API starts, the `postgres-extensions` job runs `scripts/db-app-role.sql` as the owner. It
creates the app role or updates it, sets its password, installs `pg_stat_statements` and `vector`
(see [Postgres image](#postgres-image)) and gives the role ownership of the tables. The API waits
for the job to finish, and does not start if the job fails: `docker compose logs postgres-extensions` says why. The quickstart does the same with
`quickstart/scripts/db-app-role.sql`, and so does `docker-compose.hub.yml`. `docker-compose.yml` is
for development and stays on the owner role with no job.

The API checks its own role at startup, before it touches the schema. Outside Development it refuses
to start as a superuser, a role with `BYPASSRLS`, or a member of `rds_superuser`, `azure_pg_admin` or
`cloudsqlsuperuser`. The error names the role and the reason. To run as a superuser on purpose, set
`Database__AllowSuperuser=true`; the API logs one warning at each start. A blank or `false` value
keeps the refusal, and so does any other value, such as `yes`.

- Set `DB_APP_PASSWORD` in `.env`. The stack refuses to start without it, and the API refuses an
  example value. Keep it different from `DB_PASSWORD`.
- If you set `DATABASE_URL`, it wins over the connection string the compose file builds, so point it
  at the app role too. A `DATABASE_URL` that names the owner keeps the API on a superuser.
- To rotate the app role's password, change `DB_APP_PASSWORD` (and `db_app_password` and
  `db_connection_string` if you use secret files) and run `docker compose up -d`. The job sets the
  new password on every run.
- Changing `DB_APP_USER` creates a new role and leaves the old one with `LOGIN` and ownership of
  nothing. Drop it as the owner once the API is running as the new role:
  `DROP ROLE old_name;`. If Postgres says the role still owns objects or privileges, run
  `REASSIGN OWNED BY old_name TO new_name; DROP OWNED BY old_name; DROP ROLE old_name;` in each
  database that uses it.
- Several databases in one cluster that use the same app role name run their jobs one at a time. The
  script takes a lock per database, and that does not cover a second database.
- Run ad hoc SQL, DML and anything that calls an application function as the app role, never as the
  owner: `docker compose exec postgres psql -U barako_app -d barako_cms` (or the names you set). The
  owner runs the `postgres-extensions` job, the migrations below and nothing else.
- These hand-run migrations run as the owner, because each one checks for a role that can bypass row
  level security and stops otherwise, or says in its header to run as a superuser. Run each with the
  search path pinned to the built in schema, so it uses only built in functions and operators:

  ```bash
  PGOPTIONS='-c search_path=pg_catalog,pg_temp' psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/5.0.0/role-tenancy.sql
  ```

  A file whose header sets a scope (`barako.only_role` or `barako.only_tenant`) takes it in the same
  variable: `PGOPTIONS='-c search_path=pg_catalog,pg_temp -c barako.only_role=<id>'`.

  The files are `migrations/4.6.0/sensitivity-by-capability.sql`,
  `migrations/4.6.0/rollback-sensitivity-by-capability.sql`, `migrations/4.6.0/tenant-profile-to-site.sql`,
  `migrations/4.6.0/rollback-tenant-profile-to-site.sql`, `migrations/5.0.0/role-tenancy.sql`,
  `migrations/5.0.0/rollback-role-tenancy.sql`, `migrations/5.0.0/site-field-schemas.sql`,
  `migrations/5.0.0/rollback-site-field-schemas.sql`, `migrations/5.6.1/site-fonts-schema.sql` and
  `migrations/5.6.1/rollback-site-fonts-schema.sql`. Each header gives the exact `psql` flags. Every
  name in these files resolves in `pg_catalog` or is written as `public.<name>`, so they run the same
  with the pin on. `scripts/upgrade-check.sh` and the plan that `scripts/lib-migrations.sh` prints
  use the pin for them. The rollback files also set it themselves.

  One rule on order: these files are for a volume that has not run them yet, they run before the
  `postgres-extensions` job, and once the job has run they are not run as the owner. To go back past
  an upgrade, restore the backup taken before it (see [Backup and restore](backup-and-restore.md)).
- `migrations/4.7.0/tenant-policy-restore.sql` is not on that list. Its header allows a superuser,
  and it runs as the app role, which owns the tables.
- From 6.0 no new migration needs a superuser. See [Migrations](migrations.md).

Backups are taken with `pg_dump --no-owner --no-privileges`, so whoever restores owns what the
restore creates. Restores run as the app role: the `postgres-extensions` job creates the role and
the extensions in the empty database first, the restore stream drops the `CREATE EXTENSION` and
`COMMENT ON EXTENSION` lines, and the dump is loaded with `PGOPTIONS='-c role=barako_app'`. Then
`docker compose up -d` starts the API. `scripts/restore-db.sh` does this, and
[Backup and restore](backup-and-restore.md) has the commands.

## Postgres image

The database service runs `pgvector/pgvector:pg16` in `docker-compose.yml`, `docker-compose.prod.yml`,
`docker-compose.hub.yml` and `k8s/03-postgres.yaml`. It is stock Postgres 16 with the pgvector
extension available, which the AI module uses to rank semantic search in the database.

`quickstart/docker-compose.yml` runs stock `postgres:16-alpine`, which has no pgvector. A quickstart
install ranks semantic search in the application, with the same routes and the same results.

The `postgres-extensions` job installs `vector` as the owner, so the extension exists after the first
start. It goes in schema `extensions`, which the job creates and owns, not in `public`: from the first
run `public` belongs to the app role, and an install script run by the owner should not resolve names
in a schema the app role can write to. The app role gets `USAGE` on `extensions` and no `CREATE`, and
its `search_path` is unchanged, so the type is `extensions.vector`, and the AI module names it with its
schema in every statement. A `vector` someone already installed by hand, in `public` or anywhere else, stays where it is,
and the job prints a notice saying so. A schema called `extensions` owned by another role is not used.
On a plain `postgres` image the job prints a notice that vector search in the database is unavailable
and completes. The AI module reads `pg_extension` once at start and logs which case it is, at
information level, and names `pgvector/pgvector:pg16` when it is missing. A restore drops the `CREATE EXTENSION` lines from the
dump and relies on this job to create `vector`, so run the job before the restore (`scripts/restore-db.sh` does).

### Semantic search in the database

With `vector` 0.8.0 or later installed and `Modules:AI:Enabled` on, the AI module prepares the database
in the background after the host is up. The host answers `/health` before it starts and is never held
up by it. Each step is safe to run again, and a node that starts while another one is preparing waits
for it (a session advisory lock). The waiting node ranks in the application until the first has
finished.

1. It reads `pg_extension`. With no `vector`, or one older than 0.8.0, it logs why at information
   level, creates nothing, and semantic search ranks in the application as before. It never runs
   `CREATE EXTENSION`. The owner job does not run `ALTER EXTENSION vector UPDATE` either, so a database
   that already had an older `vector` keeps it after the image moves: run that statement as the owner
   once, then restart.
2. It creates `barako_ai_embedding_vectors_<N>` in the content schema, where `<N>` is
   `Modules:AI:EmbeddingDimensions` (default 768), with a primary key on tenant and entry, an index on
   tenant and type, and on a database that enforces tenancy the same `marten_tenant_isolation` policy
   as the document tables. There is one table per dimension and it is never altered. A table of that
   name whose column has another length is left alone, logged, and search stays in the application.
3. It copies the stored embeddings of that length into the table, a tenant and a batch at a time.
   Embeddings of another length are counted and logged, not copied. A row that is already there is
   replaced only when the stored document is newer than it.
4. From then on search ranks in one statement: the tenant, the type, the model, the cosine distance
   (at most 0.6, which is a similarity of 0.4), the check that the entry is still Published and Public,
   and the limit, with entries at the same distance in id order. The ranking is exact: every visible
   entry of the tenant and type is a candidate, so a type that is a small part of a large table gets the
   same answer it would get alone. The cost of a search grows with the number of embeddings the tenant
   has for that type. No approximate index is built in this release.

`POST /api/ai/index/{type}` still writes the `ContentEmbedding` document and also writes the row, in
the same save, so a host without the extension loses nothing. A vector whose length is not
`EmbeddingDimensions` is stored as a document only, and the log says so once per request.

`POST /api/ai/index/{type}` indexes the first 500 entries of a type by id and answers `"more": true` when there are
others. `POST /api/ai/reindex` indexes the entries of a type, or of every type with `{}`, in the background: it
answers 202 with a job, reads 50 entries at a time after a cursor, commits each batch with the cursor, and goes on
from the cursor after a failure or a restart. It indexes each Published, Public entry it reaches once and none twice. An entry created or published at an id the job has already passed is not read, so start another reindex for it. An entry with no public text is skipped and counted. One reindex runs per tenant. A request for what the running job does
answers 200 with that job, and any other request answers 409. A job that has not moved for 30 minutes no longer holds the place: the next start marks it failed and begins a new one, and until a start does, its state still reads running or queued. `GET /api/ai/reindex/{id}` shows the job and
`GET /api/ai/index/{type}` shows, per model, how many entries of the type have a vector, how many were edited
since, and how many have none, and whether search ranks in the database or in the application. The last comes from the table's state and the length of the newest stored vectors, with no call to the embedding backend, so it reflects the last index run and not a live probe. All three need `manage_search_index`. The jobs are rows of `mt_doc_ai_reindex_jobs`,
which `db-migrate` makes from `migrations/6.0.0/ai-reindex-jobs.sql`, and `rollback-ai-reindex-jobs.sql` drops it
and loses only the status of reindexes still kept. The `ContentEmbedding` document is still written next to the row.

A host whose model makes vectors of another length than the setting (the default is 768) keeps working
as it did before: a search with a query of that length is ranked in the application from the stored
documents, and indexing stores them. It does not use the table until you set
`Modules:AI:EmbeddingDimensions` to the model's length and restart. That is enough: the copy in step 3
takes the stored documents of that length, so nothing is indexed again. Index a type again only when the
embedding model changed, because the stored vectors are the old model's. A search of a type whose
vectors are all of another model, with the same length, answers 409 and says to reindex. The 409 clears as soon as one entry of the type has a vector of the configured model. While a reindex runs, entries not yet indexed again are left out of the results, so read the `otherModel` count in `GET /api/ai/index/{type}`.

#### Limits on semantic search

`GET /api/public/{type}/semantic` is anonymous, and each search embeds the query and ranks every indexed
entry of the tenant and type. Three limits bound what one search and many searches cost:

- **Rate.** 60 searches a minute per client address, in a fixed window, on top of the global limit of
  100 requests a minute per address. Set `Modules:AI:SemanticSearchPermitLimit` and
  `Modules:AI:SemanticSearchWindowSeconds` to change it, and lower the first for a tenant with a lot of
  indexed content. The limit is per address, not per tenant, so a search from each of many addresses is
  counted separately. The address is the real client only when `ForwardedHeaders:Enabled` is true and the
  proxy is named (see "Client IPs behind Caddy"). Behind a proxy with it off, every visitor has the
  proxy's address and the whole site shares 60 searches a minute.
- **Time.** `Modules:AI:SemanticSearchTimeoutSeconds` is not set by default, so the database reads of a
  search (the filter read, the ranking and the check for a stale index) run with the connection string's
  `Command Timeout`, 30 seconds by default. Set it, 1 to 300, to shorten that for these reads only. A read
  that reaches the command timeout, set or not, is cancelled in the database, the connection goes back to
  the pool, and the search answers 503 with `Retry-After: 30` and a fixed message. Before 6.0 that was a
  500. The host logs one warning with the tenant and the type. Nothing is cached. A client that
  disconnects first cancels the statement the same way and is not counted as a timeout. A full pool or an
  unreachable server answers 500. A server that accepts the connection and then never answers looks like
  a read timeout and answers 503 with the warning.
- **Concurrency.** `Modules:AI:SemanticSearchMaxConcurrentPerTenant` and `Modules:AI:SemanticSearchMaxConcurrent`
  are how many searches may read the database at once, for one tenant and for the host process. Both are
  0 by default, which is off, so a host that sets nothing behaves as it did. A search holds a place only
  while it reads the database after its embedding call, not during the call and not while the response is
  written. A host without pgvector takes a place for its reads too. A search waits for a place up to
  `Modules:AI:SemanticSearchQueueSeconds` (default 2, 0 to 30, 0 refuses at once), oldest first, with room
  for four times the number of places. A full queue or an ended wait answers 429 with `Retry-After: 1`.
  The numbers count per process, so each instance has its own. A per-tenant number above the process
  number acts as the process number. A tenant at its number refuses its own visitors' searches until one
  finishes.

A search that finds no place free and the queue full is refused before its embedding call. That check is
advisory and can race, so a search that passes it can still be refused afterwards, having made its call.
Embedding calls are otherwise limited only by the per-address rate, as before.

For a public site the advised values are 4 per tenant, 8 for the process, the default wait of 2 seconds,
and a time limit of 5 seconds for a large type. Searches that wait at the embedding server hold no place,
so a slow embedder does not use them up. What those values do under load, measured with the gate alone
and one tenant sending 20 searches at once:

- A ranking of about 0.1 second: all 20 are served.
- About 0.5 second: 16 are served and 4 are refused with 429.
- About 1 second: 10 are served and 10 are refused.
- As a rough guide, the number of places times the wait divided by the ranking time is how many of a burst
  are served. A burst larger than the places plus the queue (4 plus 16 for one tenant) is refused beyond
  that at once.
- Two tenants with slow rankings can hold every process place between them. A third tenant then waits the
  full 2 seconds and is refused.

To size from that: a host with one tenant sets the per-tenant number equal to the process number, since
the process number never binds below it. A large type, where a ranking takes half a second or more, needs
larger numbers or a longer wait for a site that renders many pages at once. A client that renders pages
should retry a 429 after `Retry-After` and not treat it as an empty result.

The cost of a search grows with the number of indexed entries of the type, and the time limit bounds one
that has grown too slow. If searches answer 503, check how long the ranking takes on your database before
changing a setting.

The table has a vector column, and `pg_dump` and the restore carry it.
`scripts/restore-check.sh` restores a database with one. The `db-assert` and `db-migrate` commands do
not know the table: they work from the tables the host declares, and the module makes this one itself
when it starts, so a clean `db-assert` says nothing about it and `--status` never lists it.

The data directory and the Postgres major version are the same, so an existing volume starts as
before. The image is Debian based where the old one was Alpine, and the `postgres` user is uid 999
instead of 70. On Kubernetes, if a volume was written by the Alpine image, set its owner to 999
(or `fsGroup: 999`) before the pod starts. Pull the image on the host before you recreate the
container so the swap is one restart.
## Connection poolers and advisory locks

Startup and the background sweeps take Postgres session advisory locks: one to apply the schema, one
each for the scheduled-content sweep, the workflow run retention sweep, the webhook delivery
retention sweep and the deleted object sweep (two, one for tenant documents and one for roles). A session lock lives on
one server connection. Connect barakoCMS to Postgres directly or through a pooler in session mode.
A pooler in transaction mode hands each statement to whichever server connection is free, so the
lock can be taken on one and released on another, and a lock can be left held with no owner.

The schema lock does not wait forever. A host that cannot get it within five minutes stops with an
error naming the lock key (`8242026003`) and the Postgres pid holding it. Set
`Schema__ApplyLockTimeoutSeconds` to change the wait. The sweeps skip a tick when they cannot
get their lock, and their writes check state again before they act, so a second instance taking over
mid-sweep does not repeat a transition. Each sweep (scheduled content, workflow run retention, webhook delivery retention, deleted objects) also asks Postgres whether it still owns its
lock before every tenant, and stops if it does not.

barakoCMS detects a transaction-mode pooler by running two statements on the lock connection and
comparing the Postgres backend pid. This is best effort and can miss on a quiet pooler that hands
both statements to the same backend. If they differ it logs an error naming the lock key, once per
process. Nothing else changes by default. Set `Leadership__RefuseBehindPooler=true` to make the sweeps skip their
ticks and the schema lock fail startup with the same message, instead of running with a lock that
cannot hold.

See [migrations.md](migrations.md) and [deploy-on-a-managed-platform.md](deploy-on-a-managed-platform.md).

## Postgres on a small server

Postgres ships with settings for a machine of unknown size: `shared_buffers` 128MB,
`random_page_cost` 4 (a spinning disk), `jit` on. `docker-compose.prod.yml` and the quickstart set
them for a 2 GB VM that also runs the API, and every value is a variable you can set in `.env`:

| Variable | Default (2 GB) | 4 GB | 8 GB | Postgres stock |
| --- | --- | --- | --- | --- |
| `PG_SHARED_BUFFERS` | `512MB` | `1GB` | `2GB` | `128MB` |
| `PG_EFFECTIVE_CACHE_SIZE` | `1GB` | `2GB` | `5GB` | `4GB` |
| `PG_WORK_MEM` | `4MB` | `8MB` | `16MB` | `4MB` |
| `PG_MAX_CONNECTIONS` | `100` | `100` | `100` | `100` |
| `PG_RANDOM_PAGE_COST` | `1.1` | `1.1` | `1.1` | `4` |
| `PG_JIT` | `off` | `off` | `off` | `on` |

How the numbers are picked:

- `shared_buffers` is about 25% of the machine's RAM.
- `effective_cache_size` is a planner hint, not an allocation. It is about 50% of RAM on 2 GB, where
  the API and console take roughly 400 MB, and closer to 60 to 75% on the larger sizes.
- `work_mem` is per sort or hash, per connection, so `max_connections` times `work_mem` plus
  `shared_buffers` has to fit in RAM with room to spare. On 2 GB that is 100 x 4MB + 512MB, about
  900 MB at the worst case. `max_connections` stays at the stock 100 so the API's connection pool
  keeps fitting; lowering it can turn a busy minute into `too many clients` errors.
- `random_page_cost` 1.1 assumes an SSD, which every current cloud VM disk is. On a spinning disk
  set it back to `4`.
- `jit` off, because compiling a plan costs more than it saves on the small queries a CMS runs.

None of these allocate at start except `shared_buffers`, and Postgres maps that lazily, so a
container memory limit below it does not stop Postgres starting. It does let Postgres be killed
once the buffers fill, so if you cap the container's memory, set `PG_SHARED_BUFFERS` to a quarter of
that cap. On a server larger than 8 GB, or with other databases on it, size from the table rather
than the defaults.

These are starting values. The measured numbers for them are recorded in #798.

### Finding slow queries

Both files load `pg_stat_statements`, and the one-shot `postgres-extensions` service (see
[Database roles](#database-roles)) installs the extension each time the stack starts (a no-op after
the first). It runs on an existing volume too,
which a script in `docker-entrypoint-initdb.d` would not. It exits once done, so `docker compose ps`
shows it only with `-a`. To see the slowest queries:

```bash
docker compose -f docker-compose.prod.yml exec postgres psql -U barako_app -d barako_cms -c \
  "SELECT round(mean_exec_time::numeric, 1) AS mean_ms, calls, left(query, 80) AS query
   FROM pg_stat_statements ORDER BY mean_exec_time DESC LIMIT 10;"
```

Use your `DB_APP_USER` and `DB_NAME` if you changed them. `SELECT pg_stat_statements_reset();` starts
the counts again, which is worth doing before a measurement.

### Upgrading to these settings

The next `docker compose -f docker-compose.prod.yml up -d` recreates the `postgres` container with
the new settings, which is a restart of a few seconds. The data volume is not touched. To keep the
stock values, set the variables to the "Postgres stock" column in `.env`.

### Measuring delivery

`scripts/delivery-load.py` sends a fixed rate of requests for a fixed time to the list, one entry by
slug and `GET /api/public/site`, and prints p50, p95 and errors for each. It needs only `python3`:

```bash
python3 scripts/delivery-load.py --base-url https://$DOMAIN_API --type post --slug hello-world \
  --rate 1.5 --duration 60
docker stats --no-stream   # in a second shell while it runs, and again at rest
```

The API allows 100 requests a minute per client address by default (`RateLimiting:Global`, see "Rate
limits" below), so from one address a rate above about 1.6 a second measures the limiter instead: requests queue, then come
back as 429, and the script says so. The default rate of 1.5 stays under it.

`--type` must be publicly deliverable with a published entry at `--slug`, and the site must have a
published `site` entry; the script checks all three answer 200 before it starts. It exits 1 if any
request failed. Run it from the VM itself to measure the stack, or from outside to include the
network and Caddy.

## Rate limits

Every limit is a setting. The defaults are the limits earlier releases hard coded, so an upgrade
changes nothing until you set one. Each has `PermitLimit` (requests), `WindowSeconds` and
`QueueLimit` (requests that wait for the next window instead of getting 429):

| Section | Default | Applies to |
| --- | --- | --- |
| `RateLimiting:Global` | 100 in 60 seconds, queue 10 | every request, per client IP |
| `RateLimiting:Auth` | 5 in 900 seconds, queue 0 | login, OTP and MFA, per client IP, or per visitor behind a renderer (see below) |
| `RateLimiting:Auth:Renderer` | off | an optional ceiling on the same sign-in routes, for every visitor of one renderer together. Set `PermitLimit` to turn it on, with `WindowSeconds` 900 and queue 0 unless you set them. Counted only when the renderer key is set |
| `RateLimiting:Refresh` | 60 in 900 seconds, queue 0 | token refresh, per client IP |
| `RateLimiting:Batch` | 20 in 60 seconds, queue 0 | anonymous telemetry batches, per client IP |
| `RateLimiting:Registration` | 5 in 3600 seconds, queue 0 | registration and its verification, each counted separately, per client IP. A tenant's submission policy replaces the registration count for that tenant (see `docs/multi-tenancy.md`) |
| `RateLimiting:Registration:Renderer` | 100 in 3600 seconds, queue 0 | registrations a renderer makes for one tenant's visitors together, when that tenant counts them per visitor. Counted only when the renderer key is set |
| `RateLimiting:SiteShare` | 10 in 60 seconds, queue 0 | anonymous share link redemption, per tenant and visitor |
| `RateLimiting:Lookup` | 10 in 60 seconds, queue 0 | anonymous lookups (`POST /api/public/{type}/lookup`), per tenant and visitor |
| `RateLimiting:LookupReference` | 5 in 900 seconds | anonymous lookups of one reference, from any address |

As environment variables on the `app` service, the colon becomes a double underscore:

```yaml
- RateLimiting__Global__PermitLimit=600
- RateLimiting__Global__WindowSeconds=60
```

A zero or negative `PermitLimit` or `WindowSeconds`, a negative `QueueLimit`, or a value that is not
a whole number stops the host at startup with the setting named. There is no way to turn a limit off.
Setting `Auth` or `Registration` looser than its default is allowed and logs a warning at startup,
since those two exist to slow down guessing.

The client IP is the one described in "Client IPs behind Caddy" above. Get that right first, or every
client shares Caddy's bucket.

### A renderer serving many sites

One barakoPress container renders every site it serves, so all of their reads come from one IP and
share one global bucket. Give it a key instead:

| Setting | Default | What it does |
| --- | --- | --- |
| `RateLimiting__Renderer__Key` | unset | a secret of at least 32 characters. Unset means no renderer partition |
| `RateLimiting__Renderer__PermitLimit` | `1000` | requests in the renderer's own bucket |
| `RateLimiting__Renderer__WindowSeconds` | `60` | the window for that bucket |
| `RateLimiting__Renderer__QueueLimit` | `10` | requests that wait for the next window |

A request with the header `X-Barako-Renderer-Key` equal to the key is counted in one renderer bucket
instead of its IP's bucket. A missing or wrong key is an ordinary request, counted against its IP. The
key moves a request to the renderer bucket of the global limit, and such a request is not counted by
the delivery limit below when one is set. `Batch` and `Registration` stay per IP with or without it.
The key is compared in constant time and never logged. Keep it in `.env` like the JWT key, and set the
same value in barakoPress (`CMS_RENDERER_KEY`).

Share link redemption (`POST /api/public/site/share-links/redeem`, and `.../open` for a link to one
entry or page, which shares the same budget) is limited per tenant and per
visitor by `RateLimiting__SiteShare__*` (10 a minute by default). barakoPress redeems server side,
so every visitor arrives from its IP. A redeem carrying the renderer key may also send
`X-Barako-Visitor-IP` with the visitor's address, and that address is then the visitor. The header
must be one IPv4 or IPv6 literal; anything else, or the header without a matching key, is ignored
and the socket IP is used. The tenant in that bucket is what the request names, `X-Tenant` or else
the host, because the limiter runs before the tenant is resolved. A caller sending many hosts that
resolve to one tenant gets a bucket per host, so for that caller the ceiling is the global limit.

The social sign-in code exchange (`POST /api/auth/social/exchange`) follows the same rule for the
visitor: with the renderer key and a valid `X-Barako-Visitor-IP` it is counted per visitor, and
otherwise per socket address. See `docs/social-sign-in.md`.

The routes that use the `Auth` limit are login, OTP request and verify, magic link request and
confirm (the page and the endpoint), MFA verify, MFA step-up and MFA disable. They follow the same
rule for the visitor. A request with the renderer key and a valid `X-Barako-Visitor-IP` is counted
per visitor against `RateLimiting:Auth`, on that visitor's own bucket, the way a direct sign in from
their own address is counted. One viewer's retries do not block sign in for the other viewers of a
site, and there is no shared ceiling by default, so a busy renderer does not turn real viewers away.
Without the key, with no visitor header, or with one that is not a single IP literal, the request is
counted against its socket IP as before. The lockout on the account itself applies either way.

Set `RateLimiting__Auth__Renderer__PermitLimit` to add a ceiling for all visitors of the renderer
together. It bounds a holder of the key who spreads guesses over made-up addresses to its limit in
each window, and it is off until you set it. `WindowSeconds` then defaults to 900 and `QueueLimit` to
0. A fixed window lets a burst through at the boundary of two windows, so up to twice the limit can
be tried in a short span across one boundary. A visitor's own bucket is spent first, and a request
the ceiling refuses takes nothing from the visitor's bucket, so refused retries do not use up the
ceiling and a refusal by the ceiling costs the visitor nothing. If you set it, size it to the
sign-in attempts your busiest renderer makes in 15 minutes, since viewers get 429 once it is spent.
A `PermitLimit` of 0 leaves it off.

The sign-in routes count an IPv6 visitor by its /64, as they count a socket address. The other
renderer-aware limits (site share, lookup, by-host) count the exact address the renderer names.

Device trust follows the same key. The address the CMS sees on a request from a renderer is the
renderer's own, so the device gate never sees it for a request that carries the renderer key:

- With the key and one valid `X-Barako-Visitor-IP`, MFA, OTP, magic link and social sign-in record
  the device with the visitor's address in place of the renderer's, and the password check looks the
  device up the same way. A device recorded for the renderer's address never matches a visitor. The
  user agent and `X-Device-Id` are the ones on the request the CMS receives, so a renderer that wants
  a visitor's own to count has to forward them.
- With the key and no valid visitor header (none, two, or one that is not an IP literal), no device
  is recorded, and the password check sees a device that matches nothing stored.
- Without the key, whatever other headers the request carries, it is a direct request and is
  checked and recorded as the connection it came from.

When `RateLimiting:Renderer:Key` is set, the host refuses to start if the `IDeviceGate` a sign-in
resolves is not the one barakoCMS wraps for this. A gate registered after `AddBarakoCMS` replaces it,
so register your own before `AddBarakoCMS` or in a module.

A renderer behind a proxy should use the key rather than rely on `X-Forwarded-For`. Trusting another
proxy's forwarded header widens who can choose the client IP; the key is a secret only the renderer
holds.

`RateLimitSetupTests` covers the defaults, the startup failures, the renderer bucket, the per-visitor
sign in buckets with and without the optional ceiling, a wrong key, and the device a sign-in is judged as.

### Limits that are off until you set them

Three more limits have no default. Unset, nothing changes: the routes they cover stay on the limits
in the table above. Each is on once its `PermitLimit` is set. `WindowSeconds` defaults to `60` and
`QueueLimit` to `0`. Setting `WindowSeconds` or `QueueLimit` without `PermitLimit` stops the host at
startup, since it would read as a limit that is on while it is off.

| Section | Counts | Applies to |
| --- | --- | --- |
| `RateLimiting:Delivery` | per client IP | `GET /api/public/{type}`, its `/search`, `/{slug}` and `/feed.xml`, and `/api/public/sitemap.xml` |
| `RateLimiting:ApiKey` | per API key | every request an API key authenticated, on any route |
| `RateLimiting:Policies:{name}` | per client IP, user or API key | the routes that name the policy |

```yaml
- RateLimiting__Delivery__PermitLimit=300
- RateLimiting__ApiKey__PermitLimit=1000
- RateLimiting__ApiKey__WindowSeconds=3600
```

All of these are counted on top of the global limit, never instead of it. A delivery limit above
the global one (100 a minute per client IP by default) therefore never refuses anything until
`RateLimiting:Global` is raised too. A request carrying the renderer key is not counted by the
delivery limit. It stays in the renderer bucket.

The API key quota is counted against the key the API verified, not against what the request
presents, so it follows the key across addresses and a made-up key opens no bucket: that request is
not authenticated and is counted against its IP like any other. A signed-in session is not on the
quota. One number applies to every key; a key cannot be given its own.

#### Named policies

A policy is a name, numbers and what it counts against:

```yaml
- RateLimiting__Policies__lookup__PermitLimit=20
- RateLimiting__Policies__lookup__WindowSeconds=60
- RateLimiting__Policies__lookup__Partition=Ip
```

A route in a module or in the host names it in code, `RequireRateLimiting("lookup")`, so
its numbers can change without a build. `Partition` is `Ip` (the default), `User` or `ApiKey`. With
`User` or `ApiKey` a caller who has no such id, an anonymous one for instance, is counted in one
bucket shared by every such caller.

A name is up to 64 letters, digits, dashes, underscores and dots, and must be spelled on the route
exactly as in configuration, case included. A name with a dash or a dot cannot be exported as an
environment variable from a POSIX shell, so keep to letters, digits and underscores if that is how
you set it.

The core's own names are reserved: `auth`, `telemetry`, `registration`, `registration-verify`, `site-share`, `logout`,
`tls-ask`, `delivery`, `domain-verify` (10 domain checks a minute per address, fixed), `by-host` (60 lookups a minute per address, fixed), `workflow-callback` (120 callbacks a minute per address and bucket, fixed: 64 tenant buckets plus one for a value that is not a tenant), `email-preview` (30 email template previews a minute per signed-in user,
fixed), `config-test` (6 configuration tests a minute per signed-in user, fixed) and `screen-tile-data` (60 dashboard tile data requests a minute per signed-in user, and at most 4 running plus 12 waiting at once per user, fixed, and 20 running plus 40 waiting at once per host by default, which `Screens:TileFetches:HostRunning` and `Screens:TileFetches:HostWaiting` change and a larger connection pool allows raising, a fetch past a queue is a 429 with `Retry-After`). They cannot be defined under `Policies`; the sections above set
them. A host or a module that registers its own policy named `delivery` in code stops at startup
with a message saying to rename it. A name under `Policies` that a module already registers in code
(`forms`, with the Forms module on) stops the host the same way, naming the setting. Any route
mapped by the time the API is set up that names a policy nobody defined stops the host at startup
with the route and the policy named.

#### What these counters are

Every limit on this page is counted in the memory of one API process. With two instances behind a
load balancer a client can spend each limit twice, and a restart starts every count again. A bucket
is dropped about ten seconds after its window has passed with no request, so the number held at once
is the number of distinct clients, users or keys seen in the last window, not all that were ever
seen. There is no fixed cap on that number.

`NamedRateLimitPolicyTests` covers the defaults, the settings that stop the host, a configured
policy, a forged `X-Forwarded-For`, the delivery limit and the key quota. `RateLimitStartupCheckTests`
covers a route naming a missing policy and the reserved names, on a real host.

## Connection and header limits

Kestrel runs with these limits on purpose. Each is a default in code, and the application reads
`Kestrel:Limits:*` to override it (the host does not read that section by itself). For example,
set `Kestrel__Limits__KeepAliveTimeout=00:03:00` in compose. A duration is `hh:mm:ss`. A blank value
keeps the default, and a zero or negative value stops the host at startup with a message naming the
key. To lift a connection cap on purpose, set it to a very large number.

| Setting | Default | Why |
| --- | --- | --- |
| `Kestrel:Limits:RequestHeadersTimeout` | 15 seconds | a client that dribbles its headers holds a connection until this runs out |
| `Kestrel:Limits:MaxRequestHeadersTotalSize` | 32768 bytes | the framework value, large enough for big cookies |
| `Kestrel:Limits:MaxRequestHeaderCount` | 100 | the framework value |
| `Kestrel:Limits:KeepAliveTimeout` | 130 seconds | longer than a proxy's usual 120 second idle timeout, so the proxy never reuses a connection Kestrel just closed |
| `Kestrel:Limits:MaxConcurrentConnections` | 10000 | far above one node behind a proxy in normal use, and still stops a connection flood |
| `Kestrel:Limits:MaxConcurrentUpgradedConnections` | 1000 | WebSockets stay open, so they are bounded lower |

`RequestLimits:MaxBodyBytes` (10 MB) is the one request body size setting. It sets Kestrel's body
limit and the multipart form limit together. `Kestrel:Limits:MaxRequestBodySize` is refused: the host
fails to start and the message names `RequestLimits:MaxBodyBytes`.

The minimum data rates are read from two keys each, `Kestrel:Limits:MinRequestBodyDataRate:BytesPerSecond`
and `:GracePeriod`, and the same for `MinResponseDataRate`. The configuration binder cannot build the
rate object itself, so only these keys work. The request body rate is 240 bytes per second with a 5
second grace period, and the response rate is the framework's, the same values. A key left out keeps
that value. A rate of zero bytes per second, a grace period of one second or less, and a
`RequestLimits:MaxBodyBytes` of zero or less stop the host at startup, naming the key. The request line size, the HTTP/2 limits and the other limits not in the table are the
framework's.

The caps count per process, and behind a proxy such as Caddy they count the proxy's connections to
Kestrel, not users. Ten thousand connections is far more than one proxy opens. Upgraded connections
(WebSockets) are counted apart from the others, and once past 1000 realtime clients connected at
once, raise `Kestrel:Limits:MaxConcurrentUpgradedConnections`.

`KestrelLimitsTests` covers the defaults, configuration winning, the data rate keys, the refusal and
that the body and form limits follow `RequestLimits:MaxBodyBytes`.

## Content type field limit

A content type may hold at most 200 fields. Creating one with more, or adding a field that would take
it past the limit, is refused with 400. Raise or lower it with `ContentTypes:MaxFields`
(`ContentTypes__MaxFields` in compose); a value below 1 is treated as 1. A type already stored with
more fields than the limit keeps working, and only adding fields to it is refused.
`FieldCountCapTests` covers this.

## Requiring a defined content type

By default an entry can be created under a content type that has no definition, and it is stored
without validation. Set `Content:RequireContentType` to `true` (`Content__RequireContentType` in
compose) and creating such an entry is refused with 400, naming the type. The rule applies to every
create from caller input: `POST /api/contents`, the batch, the bulk import, a config apply of `contents`, and the
workflow actions that create entries. Updates are not changed, so an entry already stored under an
undefined type can still be edited. `RequireContentTypeTests` covers this.

## Upgrading

If you deployed from a bundle, its compose file and scripts are still the old release's, so take the
new bundle first. Run the snippet from the directory that holds the old bundle's directory (if you
are inside it, `cd ..` first), with `OLD` and `NEW` set to the two versions, without the v. Set
`BARAKO_TAG` in the copied `.env` to the new version: a value in `.env` wins over the new bundle's
default, so a copied old tag keeps running the old image. Run everything below from the new
directory.

```sh
OLD=6.0.0   # the release you run now
NEW=6.0.1   # the release you are moving to
BASE=https://github.com/BaryoDev/barakoCMS/releases/download/v$NEW
curl -fsSLO $BASE/barako-cms-prod-$NEW.tar.gz
curl -fsSLO $BASE/SHA256SUMS
sha256sum -c SHA256SUMS            # on macOS: shasum -a 256 -c SHA256SUMS
tar -xzpf barako-cms-prod-$NEW.tar.gz
cp barako-cms-prod-$OLD/.env barako-cms-prod-$NEW/.env
cd barako-cms-prod-$NEW
$EDITOR .env                        # BARAKO_TAG must equal $NEW; compare with .env.prod.example for new variables
```

A stack started from a checkout has no bundle directory, so skip the `cp` line and copy `.env`
from the checkout instead (`cp /path/to/checkout/.env barako-cms-prod-$NEW/.env`).

The copied `.env` carries `COMPOSE_PROJECT_NAME`, which is what keeps the new directory on the same
containers and data volumes. A bundle's `.env` has `barako-cms`. A stack first started from a
checkout used a project name compose took from the checkout directory. While the old stack is
still running, read the real name off it and copy it into `.env` as `COMPOSE_PROJECT_NAME`
exactly as printed, before the first `up` from a bundle:

```sh
docker inspect barako-postgres --format '{{ index .Config.Labels "com.docker.compose.project" }}'
```

The prefix of the volume names in `docker volume ls` is the same name. If `.env` has no
`COMPOSE_PROJECT_NAME`, the bundle's compose file now stops compose with the message
`set COMPOSE_PROJECT_NAME in .env` before anything starts, instead of starting on new, empty
volumes.

From here the steps are the same for a bundle and a checkout. Change `BARAKO_TAG` first, then pull
and stop the API. From 6.0 the API connects as the app role,
which the `postgres-extensions` job creates and hands the tables to, so the job runs before any
`db-migrate` or `db-assert`. On a 5.x volume the role does not exist yet and those commands cannot
sign in. Where the role exists but the job has not run, a migration's DDL fails as a non-owner.

```bash
docker compose -f docker-compose.prod.yml pull
docker compose -f docker-compose.prod.yml stop app
docker compose -f docker-compose.prod.yml run --rm postgres-extensions
echo "job exit code: $?"
```

Carry on only when the exit code is 0. Then check what the new build would do:

```bash
docker compose -f docker-compose.prod.yml run --rm --no-deps app db-migrate --status
```

`--status` only reads. It exits 0 when this database has had every SQL file the new build ships and
has every table the new build declares, and then the upgrade is:

```bash
docker compose -f docker-compose.prod.yml run --rm --no-deps app db-assert
docker compose -f docker-compose.prod.yml up -d
```

When `--status` lists a migration as `pending` or `not-needed`, or a table as `pending    create`, and
exits 1, migrate first:

```bash
docker compose -f docker-compose.prod.yml run --rm --no-deps app db-migrate
docker compose -f docker-compose.prod.yml run --rm --no-deps app db-assert
docker compose -f docker-compose.prod.yml up -d
```

`db-migrate` (4.6.0 and later) applies the SQL files the release ships that this database has not
had, and records each one. Do not run it against a serving API, apart from the few files
[migrations.md](migrations.md) names as safe under the old build: a file waits on the locks the API
holds, and an index built `CONCURRENTLY` does not finish while the API has a transaction open.
[migrations.md](migrations.md) covers that, what the first run does on a database that was migrated
by hand, and how to stop a run. `db-assert` exits 0 when the database already holds every object
the new build declares, and non-zero listing what is outstanding. The API is down from the `stop`
to the `up`, so read what `--status` listed before you begin.

Those steps are not optional on an existing database. `db-migrate` creates the tables a release
adds, so `db-assert` passes before you start the new build, but an
existing table is never altered: production runs `AutoCreate.CreateOnly`. So a release carrying a
change to a table you already have does not migrate it and does not skip it either, it throws on
start and the container restarts forever, with the previous one already gone. Releases that need
this ship the SQL in `migrations/<version>/`, and `db-migrate` is what applies it. An image older
than 4.6.0 has no `db-migrate`: apply the files with `psql` as each file's header says.

Read [upgrading-to-4.0.md](upgrading-to-4.0.md) before moving to 4.0, which does not boot without
its migration.

### Upgrading past 4.0.2: the trusted proxy

Before 4.0.2 this file trusted `X-Forwarded-For` from anything in `172.16.0.0/12`, which is every
container on a default Docker bridge. It now trusts only Caddy's address (see "Client IPs behind
Caddy" above). The next `up -d` creates the `proxy` network and recreates `caddy` and `app` on it.
Postgres and its volume are not touched.

- **You never set `TRUSTED_PROXY_NETWORK`.** Nothing to do. Caddy moves to `PROXY_ADDRESS` and the
  app trusts that address, so client IPs keep working. If `up` fails with a pool overlap, set
  `PROXY_SUBNET` and `PROXY_ADDRESS` as described above.
- **You set `TRUSTED_PROXY_NETWORK`.** It is still applied, so everything you trusted before is still
  trusted, and Caddy's new address is trusted on top. To close the gap this release is about, remove
  it from `.env` unless it names something other than Caddy that you do need.

## Backups

`db-backup` dumps nightly to the `postgres_prod_backups` volume, which is its own and not Postgres's,
so losing the database volume does not lose the backups. The script checks pg_dump's exit code,
proves the archive decompresses, and enforces a minimum size before rotating.

Restoring is [backup-and-restore.md](backup-and-restore.md). A backup nobody has restored is not a
backup, so do it once before you have data worth keeping.

## Known rough edges

- **Pick a tag your machine can run.** The `3.21.0` version tags of both images are
  `linux/amd64` only. Every tag from `4.0.0` on, and `:latest` of both images, carries amd64 and
  arm64. On an arm64 host (Ampere, Graviton, an Apple laptop) pinning `BARAKO_TAG=3.21.0`
  fails the pull with `no matching manifest for linux/arm64/v8`. Check before you pin an older tag:

  ```bash
  bash scripts/check-image-platforms.sh ghcr.io/baryodev/barako-cms:$BARAKO_TAG
  bash scripts/check-image-platforms.sh ghcr.io/baryodev/barako-cms-decaf:$BARAKO_TAG
  ```

  Run the line for the image you actually pull; the two are published separately and one can
  carry both architectures while the other does not. That is the same check the release workflow runs on every tag it publishes, and CI proves it
  fails on `3.21.0`. Tracked as #394.

  The console image has the same problem on its old name: `barako-admin:3.21.0` is amd64 only. It
  was the last tag built in this repository before the console split out, and this repository has
  no way to fix it. The console is published from
  [BaryoDev/barakoBrew](https://github.com/BaryoDev/barakoBrew) now, as
  `ghcr.io/baryodev/barako-brew` from barakoBrew 1.2.0 (also pushed as `barako-admin` until 2.0.0),
  and its publish workflow runs the same platform check. Do not pin the console to `3.21.0`.

  Since `4.0.0` the release workflow builds both platforms for `barako-cms` and `barako-cms-decaf`
  and refuses to publish either image's versioned tag or `:latest` unless the pushed manifest shows
  both. That gate covers this repository's own images; barakoBrew runs its own on the console image.

- **The first nightly-backup container logs a failure** (#395). `db-backup` starts as soon as Postgres is
  healthy and takes a proof backup immediately, which on a fresh stack races the API's schema
  creation. The dump comes out empty, the size guard rejects it, and you get
  `BACKUP FAILED: archive is only 368 bytes` once. That guard is the point, and nothing was written.
  Backups from the schedule are fine. Confirm with
  `docker compose -f docker-compose.prod.yml restart db-backup` after the API is up.

- **Seed data.** A fresh instance seeds demo roles, an `AttendanceRecord` content type and three
  demo entries, used to demonstrate field sensitivity. Delete what you do not want before the site
  is public. Tracked as #283.

- **TLS on a real VM is not covered by CI.** CI resolves every compose file and asserts the
  production one builds nothing, but the certificate issuance path is verified by hand.
  Tracked as #308.

