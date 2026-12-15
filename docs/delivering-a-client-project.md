# Delivering a client project on barakoCMS

The path from a clean machine to a client site you have handed over. Every other document here
answers what barakoCMS can do. This one answers what you do, in what order, and where it goes wrong.

It is written for the case barakoCMS is shaped for: one deployment, one database, several client
accounts on it. A tenant is not a technical partition, it is a client account, so most of this
document is about getting one tenant into the right state and doing it again for the next client.

If you are running a single client on a dedicated deployment, skip step 3. Everything runs on the
implicit `default` tenant with no tenant row, exactly as it did before multi-tenancy existed.

Step 5 still applies. `POST /api/tenants/members` is the only administrative way to create a user:
`Features/Users/` can list, assign roles and groups and reset a password, and cannot create. The only
other route that makes one is the anonymous `POST /api/auth/register`. On a single-client deployment
the member endpoint operates on `default` and works exactly the same way, because the tenant context
falls back to the default slug and token issuing does not require a membership row for it.

Read [multi-tenancy.md](multi-tenancy.md) before this if you have not. It sets out what is per tenant
and what is shared, and two of the answers are the opposite of the obvious guess.

## The shape of the work

| Step | What you do | Where |
| --- | --- | --- |
| 1 | Stand an instance up | Docker, one compose file |
| 2 | Decide who the platform admin is | `InitialAdmin`, seeded on first boot |
| 3 | Create the tenant | the seed file, `Seed:File` |
| 4 | Model the content, inside that tenant | the seed file, or `POST /api/config/apply` |
| 5 | Add the client's people and pick their roles | the seed file |
| 6 | Point a frontend at the delivery API | `GET /api/public/{type}` |
| 7 | Deploy behind a domain | `docker-compose.prod.yml` |
| 8 | Hand over | export, credentials, and what stays yours |

Steps 3 and 4 are in that order for a reason. Content types are tenant-scoped documents. Modelling
first and creating the tenant afterwards leaves the model on `default`, where the client's tenant
cannot see it. Create the tenant first, and model inside it.

Steps 3 to 5 are one file. It is reviewed like code, committed beside the deployment, and applied by
the seeder on the instance's first start, so the next client's instance starts from a file and not
from a run of API calls someone gets slightly different each time. The next section is that file;
the steps after it say what each part does and where it goes wrong.

## The seed file

Name it with `Seed:File` (env `Seed__File`), a path relative to the API's content root or absolute.
In a container, mount the file into it and set `Seed__File` on the API service:

```json
{
  "version": 1,
  "tenants": {
    "acme": {
      "name": "Acme Corporation",
      "domains": ["acme.com"],
      "members": [
        { "email": "editor@acme.example.com", "roles": ["Acme Editor"] }
      ],
      "config": {
        "roles": {
          "Acme Editor": { "description": "Writes and publishes Acme's blog posts", "systemCapabilities": [] }
        },
        "contentTypes": {
          "blog-post": {
            "displayName": "Blog Post",
            "isPubliclyDeliverable": true,
            "fields": [
              { "name": "Title", "type": "string", "isRequired": true },
              { "name": "Slug", "type": "slug" },
              { "name": "Body", "type": "richtext" }
            ]
          }
        },
        "permissionRules": {
          "Acme Editor/blog-post": {
            "read": { "enabled": true }, "create": { "enabled": true }, "update": { "enabled": true }
          }
        }
      }
    }
  }
}
```

It is the document `GET /api/config/export` writes, plus a `tenants` section only the seeder reads.
The top-level sections apply to the `default` tenant. Each tenant is keyed by its handle and carries
its name, its domains, its first members, and under `config` the sections the file may carry. The seed
skips some of them, named below the list of rules for a seed file:
`roles`, `contentTypes`, `permissionRules`, `queries`, `workflows`, `screens`, `connectors`, `tests` and, with the Forms module,
`forms`. A role is owned by the tenant whose `config` creates it, so a client's roles go under that
client. Members are added the way step 5 describes: by email, with no password, holding the roles
named, each found among that tenant's own roles and then the platform roles.

Two rules for names in a document. A content type name is matched ignoring case everywhere it is
read (`Order` and `order` are one type; a name that matches two stored types differing only by case,
with none spelled exactly, is refused). A workflow a module seeds is module-owned: `workflows` never
exports it, never plans to delete it, and refuses a document that names it with other content.

What the seeder does with it:

- **Applied once per file.** It records the file's SHA-256 under the setting `Seed:File:Sha256`. A
  restart with the same file reads nothing else and changes nothing, so what the client changes in
  barakoBrew afterwards is not undone by a redeploy.
- **A changed file is applied again, every section it names.** That converges those sections to the
  file, and so reverts any change made through the API since in the documents they hold, a renamed
  tenant or an edited workflow included. Sections the file leaves out are not touched. Edit the file
  only for what you mean to set again, or make the change with `POST /api/config/apply` instead.
- **Through the same engine as the API, as the host.** The file gets the checks
  `POST /api/config/apply` runs. It is applied by the host rather than a signed-in caller, so the
  capability checks a caller's apply goes through do not apply, and a section written for a caller
  is skipped (below).
- **Destructive changes are skipped, a whole document at a time.** A change the engine marks
  destructive (a removed field, a deleted workflow, a cleared credential) is never made from the
  file. A change is one document, so everything else in that document is skipped with it: a type
  that gains field B and loses field A is not updated at all, a role that gains one capability and
  loses another is not changed, and a workflow whose webhook URL moves keeps its old triggers and
  conditions too. The seeder logs a warning naming each skipped document and applies the other
  documents; make the change with `POST /api/config/apply` and `allowDestructive`.
- **A section that relies on a skipped change fails.** A rule naming field B, or a workflow
  triggered by a transition that same skipped type change adds, is checked against what is stored,
  and refused. That stops the seed for the tenant (below), and editing the failing section does not
  fix it, because the cause is the skipped one. The error says when a destructive change was skipped
  in the same tenant. Apply that change with `allowDestructive` first, then restart.
- **Anything else that cannot be applied stops the seed** and names every reason, and the hash is
  not recorded. What was applied before the refusal stays: the top-level sections, and each tenant
  before the one refused, commit as they go. Fix the file and restart, and the next start applies it
  from the top; the apply converges, so what is already there is left as it is. On the core image
  `/health/ready` reports the seed as failed until then. The Suite seeds before it starts serving,
  so there a failed seed stops the process, and a restart policy brings it back into the same failure
  until the file is fixed.
- **No secrets.** A connector names its secrets and never carries a value, and a document carrying
  one is refused. Set them after the first start with `PUT /api/connectors/{slug}`.

`siteSettings`, `queries`, `screens`, and with the Portability module `contents`, are skipped with a warning in the log:
`siteSettings` and `contents` are written as entries for a signed-in caller, the way the content routes
write them, and a screen's roles and a saved query's fields are judged against a signed-in person, so a file that
carries them is still valid and the seed applies every other section of it. Apply them
afterwards with `POST /api/config/apply`, described in step 4.

Several replicas starting on an empty database each run the seeder. More than one can apply the file
at the same time: the apply converges, so a replica that finds the work done changes nothing, and one
that loses a race on a unique name fails its seed and applies cleanly on its next start. Start one
replica first if a failed seed on the others would page someone.

---

## 1. Stand an instance up

Local first. [`quickstart/README.md`](../quickstart/README.md) brings up the API and Postgres from
published images with no build step:

```bash
cd quickstart
cp .env.example .env
# at minimum: DB_PASSWORD, DB_APP_PASSWORD, JWT_KEY (32+ characters), ADMIN_USERNAME, ADMIN_PASSWORD
docker compose up -d
```

API on `http://localhost:5005`, health on `http://localhost:5005/health`. The console is
[barakoBrew](https://github.com/BaryoDev/barakoBrew), in its own repository; it runs against this
same image.

The quickstart image is the full suite, so every module except Kubernetes is present and each one stays off or on a
mock until you give it keys. That is the right default while you are still finding out what the
client needs. Section 9 covers what picking a smaller set costs you later.

Two settings are worth deciding now rather than at deploy time.

A note on how to set any of them. The names below are configuration keys, and the `__` form is how
the .NET configuration provider reads them from the environment. That does not mean putting them in
`.env` works: a compose file passes through the variables it names and nothing else. `.env` reaches
the app only for a variable the compose file interpolates into the `app` service's `environment:`
list. Everything else is an edit to that list. `quickstart/docker-compose.yml` and
`docker-compose.prod.yml` name different sets, so check the one you are running.

**`Seed:DemoContent`** (env `Seed__DemoContent`) decides whether the instance seeds a demo
`AttendanceRecord` content type, three sample records and a workflow that sends mail. Unset, it
follows the environment: on in Development, off everywhere else. The quickstart and the production
compose both run as Production, so a client instance does not start with demo fixtures unless you ask
for them.

**`Swagger:Enabled`** (env `Swagger__Enabled`) decides whether `/swagger/v1/swagger.json` is served.
Default is on in Development and off elsewhere. You want it on somewhere, because that document
carries the tenant's own delivery paths and is what a generated frontend client is built from. See
step 6, and [the OpenAPI document](delivery-api.md#the-openapi-document) for what it holds and what
each release attaches.

Somewhere, not necessarily here. The document is anonymous: the flag is the only thing in front of
it, and a GET on `/swagger/{doc}/swagger.json` is rewritten for whatever `X-Tenant` it carries with
no check on who is asking. Turning it on publishes the full route surface, every admin route
included, plus that tenant's content model, to anyone who can reach the API. Generate the client from
a staging instance, or put `/swagger` behind the reverse proxy, rather than leaving it on in front of
a client's production deployment.

## 2. Decide who the platform admin is

The seeder creates three global roles on first boot: `SuperAdmin`, `Admin`, `User`. A fourth, `HR`,
comes only with the demo content (`Seed:DemoContent`), and a database seeded before 4.6.0 keeps the
one it has. It creates
the initial account from the `InitialAdmin` section (`ADMIN_USERNAME` / `ADMIN_PASSWORD` in the
quickstart, `ADMIN_USER` / `ADMIN_PASSWORD` in production).

That account is the platform administrator. It is yours, not the client's, and step 8 says why.

A role has an owner: the tenant it was made in, or the platform for the seeded roles every tenant
shares. A role you create for one client is that client's: another tenant does not list it, read it
or hold it, and `GET /api/roles` in a tenant lists its own roles and the platform roles. Changing a
platform role such as `Admin` takes `manage_platform_roles`, which only SuperAdmin holds by default.
[access-control.md](access-control.md) has the rules.

Naming rules that are not cosmetic:

- Do not hand a client's staff the seeded `Admin` role. Not because of the role name, which means
  nothing on its own in 4.0: `Auth:LegacyRoleFallback` defaults to **false**, so a gate listing
  `Admin` as a fallback does not open for a caller merely named that. The reason is that the seeded
  `Admin` role carries twenty system capabilities outright, and those are what open the gates.
- A deployment mid-upgrade, whose roles have no capabilities yet, sets
  `Auth:LegacyRoleFallback=true` (env `Auth__LegacyRoleFallback`) to get the 3.x behaviour back
  while it migrates, then turns it off again. [access-control.md](access-control.md) has the
  migration table.
- You cannot create a second role with a seeded name. `SuperAdmin`, `Admin` and `User` are
  reserved and both role create and role update refuse them. `HR` is not reserved from 4.6.0.

## 3. Create the tenant

The seed file's `tenants` section creates it on the first start. After that, tenants are platform
admin only: `POST /api/tenants` and `PUT /api/tenants/{handle}` require the `manage_tenants`
capability, which only SuperAdmin holds by default.

The handle is 3 to 40 characters of `a-z`, `0-9` and hyphens, and some are reserved. A tenant is
its handle, name, domains and whether it is active. Its logo, about text, location, social handle,
email and contact link are fields of its `site` entry ([site-settings.md](site-settings.md)), and a
request that sets one of them here is refused with a 400 that names the site field.

Creating the tenant through `POST /api/tenants` provisions **you** as an active `Admin` member of it
in the same transaction. Without that, the tenant would exist with no memberships and the token
issuer would refuse a token for it to everyone including its creator. The seeder acts as nobody, so a
tenant it creates has exactly the members the file lists: list yourself if you will work inside it.

`GET /api/tenants/{handle}/public` serves the tenant's name and that profile anonymously, read
from the published site entry, which is what a client's sign-in page or landing page reads. That
endpoint needs no token. A renderer reads the same values, and the rest of the site, from
`GET /api/public/site`.

### Getting into the tenant

Every authoring call after this has to be made *inside* the tenant. Two things have to line up: the
token has to be minted for that tenant, and the request has to resolve to it.

Resolution order is the `X-Tenant` header, then a registered custom domain, then the host's leading
subdomain (ignoring `www`, `app`, `api` and `admin`), then `default`.

From curl, use the header on both the login and the call:

```bash
TENANT=acme

TOKEN=$(curl -s -X POST "$API/api/auth/login" \
  -H "X-Tenant: $TENANT" -H 'Content-Type: application/json' \
  -d '{"username":"admin","password":"YOUR_ADMIN_PASSWORD"}' \
  | python3 -c 'import json,sys; print(json.load(sys.stdin)["token"])')

curl -s "$API/api/content-types" -H "Authorization: Bearer $TOKEN" -H "X-Tenant: $TENANT"
```

A token minted for one tenant and sent with another tenant's header is refused with 403 by
`TenantAccessMiddleware`, so the two cannot drift apart silently.

From barakoBrew, you sign in and then switch. The console derives `X-Tenant` from the token's own
`tenant` claim, so at the login screen there is no header at all and you land on whichever tenant the
host resolved to. The tenant switcher then calls `GET /api/me/tenants` and `POST /api/me/switch` to
swap your access token for one scoped to the tenant you picked. The switch returns no refresh token;
keep the one from sign-in and send it with the new tenant's `X-Tenant` to refresh there.

The switch request names the tenant in `tenant`:

```bash
curl -s -X POST "$API/api/me/switch" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"tenant":"acme"}'
```

The field used to be spelled `club`, and an API older than this change knows only that name. `club`
still works as an alias. Send one of the two: a request that sets both to different tenants is
refused with a 400.

### Custom domains

Set a tenant's domains with the tenant itself: `domains` in the seed file, or the same field on
`PUT /api/tenants/{handle}` later.

Enter bare hosts. They are stored the way requests are matched: lower case, a leading `www.` and a
trailing dot removed, so `acme.com` also answers `www.acme.com`. A scheme, port, path or wildcard is
refused, and so is a domain another tenant already holds, with the holder named. Leaving `domains`
out of an update keeps what is stored; an empty list clears it. The change routes on the next
request, because every tenant write clears the cached domain map.

A renderer that serves several sites finds the tenant for a host with
`GET /api/tenants/by-host/{host}`, which is anonymous and answers only the handle.

With `CORS:AllowTenantDomains` on and Caddy's on-demand TLS asking the API, that `PUT` is the whole
change: the domain passes CORS and gets a certificate on its first request, with no config edit and
no restart. See [A client's own domain, with no config edit](deploy-in-production.md#a-clients-own-domain-with-no-config-edit).

`Branding` is not writable through the API and is on its way out. A site's identity, profile and
theme belong in the `site` entry (#793, #885).

`Multitenancy:RefuseUnknownHosts` turns a host that matches no tenant into a 404 instead of quietly
serving the default tenant. It is off by default because a single-tenant deployment legitimately
answers on a host nobody registered. Turn it on once every client has a domain row.

## 4. Model the content, inside the tenant

Content types are tenant-scoped, so they go under the tenant's `config` in the seed file. Once the
instance is up, the same document is the way to change the model: `POST /api/config/plan` says what
a document would create, change or destroy without writing anything, and `POST /api/config/apply`
applies it to the tenant the request is in, refusing a destructive change unless `allowDestructive`
is sent. It answers 409, as the content type routes do, for a type with a field change running and
for a document leaving out a field a block binding names; a plan lists those under `conflicts`. Both take `{ "document": { ... } }`, need the `manage_config` capability, and check each
section against the capability its own routes ask for. `GET /api/config/export` writes a tenant's
configuration in that shape, which is how a model built by clicking becomes a file. The worked
example of a schema is [`examples/blog-starter`](../examples/blog-starter/), a real blog schema and
a frontend that reads it.

To hand the same setup to many tenants, give the document a `package` header (a name and a version)
and install it with `POST /api/config/packages/install`. That applies it as `apply` does, in one
transaction, and records which solution package and version the tenant runs. The plan has to be read
first: install needs the hash the plan returned. See [solution-packages.md](solution-packages.md).

Or build it in the admin under **Content Types**. The admin's field editor sets a field's
sensitivity at the point the type is created.

Or start from a blueprint: `POST /api/content-types/blueprints/blog` creates post, category, author
and page in one call, and `events`, `portfolio` and `docs` do the same for their sites. It refuses
rather than replaces a type that already exists. [blueprints.md](blueprints.md) has the field sets
and how to ship your own.

A site's own settings (name, navigation, theme) belong in the `site` blueprint, described in
[site-settings.md](site-settings.md). Content that already lives somewhere else can come in two
ways: a collection sync reads it from a request or a feed on a schedule
([collection-syncs.md](collection-syncs.md)), and a collection push lets the source send it with
`POST /api/collections/{type}/push` ([collection-push.md](collection-push.md)).

Four decisions in this step are worth making deliberately.

**Public delivery is opt in.** `isPubliclyDeliverable` defaults to false. Without it,
`/api/public/{type}` returns 404 whatever the entries underneath say. The switch is on the create
body, on the toggle in the admin's content type screen, and on
`PUT /api/content-types/{name}/public-delivery`. Setting `PublicDelivery:RequireAcknowledgement` to
true makes the enable call refuse unless it carries `acknowledgeExposure`, and the refusal names how
many published entries the decision would expose. It defaults to false.

**A singleton type holds one entry.** `isSingleton` defaults to false. Set it true for the values a
site shows on every page (address, phone, an emergency number, opening hours, footer text, social
links) and a second entry of that type is refused, so the settings stay one entry rather than a list
that grows a second row the first time somebody clicks New. Editing the entry that is there is not
affected. It is on the create body and on the type as the API reports it, so a console can show one
edit screen instead of a list; there is no endpoint to change it afterwards.

Two things the cap does not do. It counts entries of every status, so archiving the one entry does
not free the slot; that takes `DELETE /api/contents/{id}/erase`, which needs SuperAdmin and the
`erase_content` capability. And a config apply of `contents` is not capped: it runs during a restore, where
dropping rows the document holds would lose content. A document with two entries of a singleton
type lands both.

**A slug field is what makes `/api/public/{type}/{slug}` exist.** A field of type `slug`, or failing
that a Public text field named `slug`. Without one that route is 404.

**`eventSourced` is permanent.** It defaults to false, which is every content type that exists today:
the document is the source of truth and events are still appended for history and workflows. Setting
it true makes the event stream authoritative, and the choice is recorded against the *name*, so it
survives deleting the type and creating it again. [event-sourced-content-types.md](event-sourced-content-types.md)
has what that commits you to.

There is no general content-type update endpoint and no delete endpoint. What can be changed after
the fact is exactly three things: public delivery, one field's sensitivity
(`PUT /api/content-types/{name}/fields/{field}/sensitivity`, admin only, and lowering a level requires
`acknowledgeDisclosure` because it is retroactive), and a search-text rebuild
(`POST /api/content-types/{name}/rebuild`). Field names, field types and reference targets are
load-bearing once entries exist. Model as if the shape is close to final, because in practice it is.

### Test cases in the document

A configured system can carry test cases in the `tests` section of the same document. A case says what
should happen when something is saved: the entries that exist first, the event, and what must be true
afterwards. A server stores, checks and exports cases, and [`POST /api/config/test`](config-tests.md) runs them.

```json
{
  "version": 1,
  "tests": {
    "invoice-approved-emails-supplier": {
      "description": "Saving an approved invoice emails the supplier once",
      "given": {
        "entries": [
          { "ref": "inv1", "type": "invoice", "state": "Approved", "data": { "supplierEmail": "a@example.com", "total": 120 } }
        ],
        "responses": { "notify-erp": { "status": 200, "body": "{}" } }
      },
      "when": { "event": "save", "entry": "inv1" },
      "expect": {
        "emails": [ { "to": "a@example.com", "subject": "Invoice approved", "bodyContains": "120" } ],
        "requests": [ { "request": "notify-erp", "method": "POST" } ],
        "entries": [ { "ref": "inv1", "state": "Approved" } ],
        "runs": [ { "workflow": "invoice-approved", "status": "Succeeded" } ],
        "none": [ "sms" ],
        "skipped": [ "payments-capture" ]
      }
    }
  }
}
```

- The key is the case's name across deployments: lowercase letters, digits and hyphens, 1 to 60
  characters. A `ref` has the same shape and names an entry inside the case.
- `description` is optional plain text, up to 200 characters, with no control or format characters.
- `when.event` is `save`, `transition` (`when.entry` names a given entry, `when.transition` the move, and `when.data` the
  fields it takes) or `schedule` (`when.now` is the moment the schedule workflows are swept as of). An event the server does
  not know is refused, and the answer lists the ones it knows. An entry in `when.entry` that `given` does not give is a new one, and needs `type`. One that `given` gives is
  updated: `when.data` is laid over its values, and the workflows for an update run, not the ones for a create.
- A field a case does not have is refused and named, so a typo is not skipped. A case has no field that
  names a user: it acts as the system.
- `expect` has to expect something. Each item under `emails`, `sms`, `requests`, `entries` and `runs`
  says what to match, and an item that is empty or null is refused. An email or an sms gives at least
  one of `to`, `subject` (email only) and `bodyContains`. An expected entry gives its `ref` and at
  least one of `state` and `status`, since a ref alone matches nothing a case did not already give. An
  expected run may give only its `workflow`, which means the workflow ran, with any status. The text
  of `to`, `subject` and `bodyContains` (and of a request's `bodyContains`) is plain text of 1 to 200
  characters on one line, so a fragment that spans lines cannot be matched. A number in `data` has to
  be one the store can write back, so `1e400` is refused, and a blank field name in `data` is refused. `none` lists kinds of message that must not be sent
  (`emails`, `sms`, `requests`), or of outcome that must not be left (`created`, `published`, `builds`). `queries` (a saved
  query and its row count), `created` (an entry a workflow made), `published` (a stored Publish message) and `builds` (a
  pending BuildHook build) are the other kinds, described in [Running test cases](config-tests.md). `skipped` lists module actions the case lets be skipped: a run that skips an
  action the case does not list fails the case.
- A content type, a workflow or a lifecycle state a case names has to exist in the tenant, or for a
  type and a workflow in the same document. The section is checked after the others, so a case may
  name a type or a workflow the same document creates. Content type names match ignoring case. A
  refusal names the case, the field and what is missing, so a caller who holds `manage_config` can
  learn which names exist.
- The test tenant has no request definitions, since a request is not part of a config document. A case
  whose workflow has a Request step is reported `notRun` and names the missing request, so a `requests`
  item can match only what a Webhook step would send.
- A request is not part of a config document, so a case may name a request the tenant does not have.
  The name is checked for shape, the case is stored, and the plan carries a note for each such request
  that names the case and the request. A request that is deleted counts as missing. The case is reported
  `notRun` when it is run, if a workflow it fires needs the request.
- Removing a type, a workflow or a lifecycle state that a stored case names does not touch the case.
  The case stays, and the tenant's own export is then refused when it is applied back, installed as a
  package or imported as a tenant, with a message that names the case and what is missing. Change the
  case or remove it (a document without it, with `allowDestructive`), or bring back what it names.
- A tenant holds at most 200 cases (`Config:Tests:MaxCasesStored`, up to 1000), a case gives at most 20
  entries (`Config:Tests:MaxEntriesPerCase`, up to 100), and a case is at most 64 KiB as JSON. A
  setting out of range stops the host at start.
- Cases are per tenant, and the same key may be used by two tenants. A document that leaves `tests`
  out does not touch the stored cases. A document that has it holds exactly these: a case it leaves
  out is a destructive change, so it needs `allowDestructive`. An export has the section only when the
  tenant holds a case, with the keys in order. A solution package and a tenant export carry cases the
  same way, and erasing a tenant removes them. An existing database needs
  `migrations/6.0.0/config-test-cases.sql`, and `rollback-config-test-cases.sql` drops the table.

### Console screens in the document

The stored list, form and dashboard screens of the console are the `screens` section, keyed by slug, with
their roles by name. A dashboard names saved queries, which the `queries` section carries, so one document
holds a dashboard and the queries behind it. A screen needs the `manage_screens` capability as well as `manage_config`, it is
checked by the same code as `POST /api/screens`, and a screen the document leaves out is a
destructive change. An export that has `screens` applied to a server older than this section is
refused, with the section named. A stored screen that has gone stale, say one that names a field
removed from its type, blocks any document that carries it back until it is fixed. The rules are in
[screens.md](screens.md#in-a-config-document).

### Reusing a model across clients

If several clients get the same shape, keep the house model in one file and apply it to each
tenant: under each tenant's `config` in a seed file, or with `POST /api/config/apply` in the tenant.
A document names no tenant, so it can be applied in any of them. Its `roles` are created in the
tenant it is applied to, and its `permissionRules` land on that tenant's roles, so one client's file
never reaches another client's roles. The exception is a platform role every tenant shares, such as
`Admin`: changing it, or its rules, takes `manage_platform_roles`, and since a rule names a content
type by its name, a rule removed from a platform role is removed for every tenant with a type of that
name; the plan names those tenants in a note. Export one tenant with `GET /api/config/export` to
start the file: it holds that tenant's own roles and leaves out the seeded roles and the platform
roles, which are not tenant configuration. The rules a platform role holds are still exported, marked
`"platform": true`. On an install that has no role of that name, apply skips such a rule and the plan
says so in a note; an unmarked rule for a missing role is still an error. The same goes for a
tenant moved with the tenant export: create its platform roles on the target first, then apply the
config again to bring those rules in.

The Portability module adds a `contents` section to the config engine, so entries move with the
types. `GET /api/config/export?sections=contentTypes,contents` downloads content types and their
content as one JSON document, and `POST /api/config/apply` applies it **into the calling tenant**.
The module's own routes under `/api/portability` were removed in 6.0, and a document they wrote is
still accepted unchanged. Add `&types=article,author` to export only those types and their entries,
which also keeps a large site under `Portability:MaxImportRecords`. A blank `types`
answers 400, and it takes at most 100 names of 200 characters each.

Content types are upserted by name, so applying an evolved document updates rather than duplicates
them. Entries in the same document do not: every record in the apply gets a fresh id, so applying
into a tenant that already has them adds a second copy of each. Apply a document's entries once,
into a new tenant, and evolve the type from then on.
Content is recreated through events, so applied entries have real history.

An apply checks what the create endpoints check. Each type is validated as `POST /api/content-types`
validates it, and each entry goes through the same write path as `POST /api/contents`, lifecycle
hooks included, in one transaction where each entry is written before the next is checked. One
refused type or entry refuses the whole document with a 400 naming it, and nothing is written. A
reference to another record in the document follows that record to its new id; a reference to content
left behind in the source tenant is refused. An entry whose unique slug is already taken is refused, which is what applying into
a tenant that already has the entries does for any type with a slug.

Treat the document as sensitive. It contains whatever the content contains, and it leaves the system's
access control behind the moment it is downloaded.

## 5. Add the client's people, and pick their roles

The first members come from the seed file's `members`. After that, it is five endpoints, all
scoped to the caller's *current* tenant rather than one named in the path, and all gated on
`manage_tenant_members`, which SuperAdmin and Admin hold by default.

| Method | Route | What it does |
| --- | --- | --- |
| GET | `/api/tenants/members` | the roster, newest first, paginated; members who joined in the same instant come back in a fixed order |
| POST | `/api/tenants/members` | add a person by email, with roles and an optional profile |
| PUT | `/api/tenants/members/{userId}` | change their roles, status or profile |
| DELETE | `/api/tenants/members/{userId}` | mark them removed |
| GET | `/api/tenants/members/roles` | the roles you may assign in a tenant |

barakoBrew has all of this on the Tenants screen.

What happens when a member is added, from the file or with `POST /api/tenants/members`:

- If no user has that email, one is created with **no password**. Their username is the email address,
  or the email plus a suffix if that username is already taken.
- If the user already exists anywhere in the deployment, they are linked, not duplicated. A user is a
  global identity.
- Re-adding somebody previously removed reactivates their existing membership row rather than
  creating a second one, so their join date and their history survive.
- SuperAdmin cannot be granted here. It is a platform role, and handing it out through a per-tenant
  surface would let an administrator of any tenant mint themselves platform access.
- A removal marks the row `Removed`. Nothing is deleted, because the audit trail and a later re-add
  both read it.

### How the client's person actually signs in the first time

An invited account has no password, so password login will not work for them. They sign in with an
emailed code:

```http
POST /api/auth/otp/request   { "email": "editor@acme.example.com" }
POST /api/auth/otp/verify    { "email": "editor@acme.example.com", "code": "123456" }
```

The admin's login screen has this as **Email me a sign-in code**. `otp/request` always answers the
same way whether or not the address exists, so a failure to send shows up in the logs and not in the
response. The one exception is a deployment outside Development with no email provider configured
(only the mock is registered): every request gets a 503, whatever the address, since nothing would
be sent.

Verify mints the same token pair password login does, and the token issuer still checks
membership, so proving control of the mailbox says who you are and not which tenants you may enter.

Two things follow from this that you should tell the client up front:

- **Email has to work before anybody can be invited.** Without a provider module registered and
  credentialled, the core registers a mock that logs and delivers nothing. Register
  `SmtpEmailModule` (the suite image already has it) and set `Modules:Email.Smtp:Host`, with the
  sender in Settings, Email in the admin. [configuring-email.md](configuring-email.md) covers where each
  value comes from and why the key can never be read back.
- **An invited member cannot set their own password.** `POST /api/me/password` verifies the current
  password before changing it, and they have none. Either they keep using the emailed code, or a
  SuperAdmin sets one for them with `POST /api/users/{userId}/password`, which needs the
  `manage_users` capability that only SuperAdmin holds by default.

### Which role to give them

Do not hand a client's staff the seeded `Admin` role. It carries `manage_tenant_members`,
`manage_user_membership`, `manage_user_groups`, `manage_api_keys` and `view_audit_log`, and two of
those reach past their tenant. Section 10 names both.

Build a role for the client instead, out of content permissions and nothing else. `POST /api/roles`
and `PUT /api/roles/{id}` take the same body and need the `manage_roles` capability, which only
SuperAdmin holds by default, so this is yours to do rather than theirs:

```json
POST /api/roles
{
  "name": "Acme Editor",
  "description": "Writes and publishes Acme's blog posts",
  "systemCapabilities": [],
  "permissions": [
    { "contentTypeSlug": "blog-post",
      "read":   { "enabled": true },
      "create": { "enabled": true },
      "update": { "enabled": true },
      "delete": { "enabled": false } }
  ]
}
```

Permissions are additive across a user's roles, granted if any role allows. Row-level scope is
a condition on the rule, so "a member reads only their own rows" is
`{"read": {"enabled": true, "conditions": {"$createdBy": {"_eq": "$CURRENT_USER"}}}}`. Field-level
masking is separate again and lives on the content type's schema.
[access-control.md](access-control.md) is the full picture of all three layers.

Then assign that role through the membership, not through the user:
`POST /api/tenants/members` on the way in, `PUT /api/tenants/members/{userId}` afterwards.

Know what a custom role can reach. Since #443 closed, no core or module endpoint gates on a role
name: every one takes a capability. So a role called `Acme Editor` granted `manage_content_types`
creates content types, granted `manage_public_delivery` toggles public delivery and changes field
sensitivity, and granted `export_content` exports the entries of a tenant through config export. Decide those grants
deliberately rather than assuming a name keeps them out.

What keeps the deployment yours is `manage_roles`, which only SuperAdmin holds by default and is
absent from `SystemCapabilities.AdminDefaults`. Grant it to a client-facing role and that role can
grant itself anything else. Content itself is different: the content endpoints go through the
permission resolver, so a custom role reads, writes and publishes entries exactly as its permissions
say.

## 6. Point a frontend at the delivery API

The client's public site reads [the anonymous delivery API](delivery-api.md). No token, no cookie, no
API key. It is a separate surface from `/api/contents`, which is the authoring API and requires a
bearer token.

```http
GET https://api.example.com/api/public/blog-post?page=1&pageSize=20&sort=-publishedAt
GET https://api.example.com/api/public/blog-post/hello-world
GET https://api.example.com/api/public/blog-post/search?q=marten
GET https://api.example.com/api/public/blog-post/feed.xml
GET https://api.example.com/api/public/sitemap.xml
```

Three things have to be true before an entry is delivered, and no query parameter turns any of them
off: the type is marked publicly deliverable, the entry's status is `Published`, and the entry's
document sensitivity is `Public`. Any field not marked `Public` is stripped from the payload. Filters
and sorts work only on public fields, and naming any other field is a 400 rather than being ignored,
because filtering on a field you cannot read is an oracle.

Multi-tenant note: delivery resolves the tenant the same way everything else does. A frontend on a
custom domain or a subdomain needs nothing extra. A frontend on a shared host has to set `X-Tenant`
itself. That header is accepted from any caller on purpose, and it is how path-based routing works:
naming a tenant is not the same as reaching its data, because anonymous callers only ever see what a
tenant published.

**CORS is where this goes wrong first.** The browser origin serving the site has to be in the API's
allowed origins (`ALLOWED_ORIGINS` in the quickstart, `FRONTEND_ORIGINS` in production). If it is
not, the fetch fails in the browser while the same URL works in curl, and it looks like the API is
down.

**Do not render richtext through `innerHTML`.** The CMS stores it verbatim. The blog-starter example
uses `textContent` and says why.

### Images and files

The Files module is how a site serves images. `POST /api/files` is a multipart upload; send
`isPublic=true` in the form to make the file anonymously readable, because the default is private and
fails closed. The frontend then reads `GET /api/public/files/{id}`, which is anonymous, cached for a
day, and 404s for anything not marked public so private ids cannot be probed. With an object store
configured it redirects to the object's URL; on Postgres storage it proxies the bytes.

Three limits to plan around before you promise the client an image workflow:

- **10 MB per file**, and only `image/png`, `image/jpeg`, `image/gif`, `image/webp`, `image/avif` and
  `application/pdf`. SVG is deliberately not on the list, because a public SVG opened directly would
  run script on the API's origin. Vector art has to be an external URL.
- **Uploading is the `upload_files` capability**, not a content permission. Grant it to the custom
  role from step 5 and the client's editor can upload and describe files, and download and remove
  their own; without it they cannot upload anything. Add `manage_all_files` for a role that should
  also download and remove what other people uploaded, as Admin does.
- **The API has a media library; the console does not yet.** `GET /api/files?q=&contentType=image/`
  lists and searches uploads, `PATCH /api/files/{id}` sets alt text and a caption, and
  `GET /api/public/files/{id}/meta` hands them to the frontend for a public file. Before deleting,
  `GET /api/files/{id}/usage` lists the entries that reference the file, and `DELETE /api/files/{id}`
  refuses with a 409 naming them until you pass `?force=true`. The grid and picker are barakoBrew's
  half of #113. Image variants are `?w=` on either download route; see `image-variants.md`.

If you use the S3 module instead of Postgres storage, the bytes are outside the database dump and
that bucket needs its own backup.

### Generating a client instead of hand-writing one

`/swagger/v1/swagger.json` carries the deployment's own delivery paths, not just the static routes:
the content types you created appear in it as real paths and schemas, per tenant. Turn Swagger on
(`Swagger__Enabled=true`) and fetch that document with the right `X-Tenant` to generate a typed client
for the client's frontend. It is invalidated when a type is created, when public delivery is toggled
and when a field's sensitivity changes, so it tracks the model.

There is no first-party generated client yet and no .NET client. Section 10.

### Previewing drafts

`POST /api/preview` mints a 30 minute token for one entry in the resolved tenant. It is authenticated,
and the caller also needs `read` on the entry, so minting a token is not a way around the permissions
that guard reading it normally. A slug read served under a valid `?preview=` token answers
`no-store` and can return an unpublished entry. The route is deprecated: the token is an entry share
link underneath, and [site-settings.md](site-settings.md) describes the links that replace it, which
last longer, carry a label and keep the key out of the URL.

There is no button for this in the admin. A frontend that wants preview links calls that endpoint
from its own code. Deferred deliberately, and recorded here so nobody goes looking for a screen that
does not exist.

### Getting the client to review

Stage in place. There is no staging copy to build or promote, the client reviews on their own tenant
and nothing reaches visitors until you let it. The reasoning is in D38 in [DECISIONS.md](../DECISIONS.md).

1. **Hold the site back.** Set the site `Mode` to `Holding` (or `Private` if the API itself must
   refuse visitors) while the first build goes in. See [site-settings.md](site-settings.md).
2. **Keep new entries in Draft.** A Draft is not delivered. Give the client a share link for an entry,
   or for the whole site on a `Private` site. Links carry a label and last longer than a preview token.
3. **Carry model changes as configuration.** Send the reviewed file to `POST /api/config/plan` to show
   what changes, then to `POST /api/config/apply` once. There is no CLI.
4. **Schedule the launch.** When the client approves an entry, set `scheduledPublishAt` rather than
   publishing by hand. See [scheduling.md](scheduling.md).
5. **Open the site.** Set `Mode` back to `Live`.

Tell the client which role reviews and which publishes. Staging shares the production database, so
the role is what stops a review edit going out.

## 7. Deploy

[deploy-in-production.md](deploy-in-production.md) is the procedure. Short version: there is one
production compose file, `docker-compose.prod.yml`, it runs published images with Caddy in front, and
it refuses to start rather than booting on a placeholder.

```bash
VERSION=6.0.0   # the release you are deploying, without the v
BASE=https://github.com/BaryoDev/barakoCMS/releases/download/v$VERSION
curl -fsSLO $BASE/barako-cms-prod-$VERSION.tar.gz
curl -fsSLO $BASE/SHA256SUMS
sha256sum -c SHA256SUMS   # on macOS: shasum -a 256 -c SHA256SUMS
tar -xzpf barako-cms-prod-$VERSION.tar.gz
cd barako-cms-prod-$VERSION
cp .env.prod.example .env
$EDITOR .env
docker compose -f docker-compose.prod.yml config   # resolves every variable, exits non-zero on the first one missing
docker compose -f docker-compose.prod.yml up -d
```

The bundle is attached to each release and holds everything the compose file mounts, so the machine
needs Docker and these commands, not a checkout of the repository. Extract with `-p`: under a strict
umask (027 or 077) tar would otherwise drop the archive's modes, and the role job reads the mounted
SQL as another user. Upgrading a bundle deploy starts with the new bundle, see
[deploy-in-production.md](deploy-in-production.md#upgrading). Copy the old `.env` into the new
directory and set `BARAKO_TAG` in it to the new version, because a value in `.env` wins over the
new bundle's default. Keep `COMPOSE_PROJECT_NAME`: for a stack first started from a checkout that
is the project name `docker inspect` reads off the running container, and the bundle's compose file
stops with a message when `.env` has none, instead of starting on empty volumes. The Compose plugin
must be 2.16.0 or later.

The required variables are `DOMAIN_API`, `ACME_EMAIL`, `FRONTEND_ORIGINS`, `BARAKO_TAG`,
`DB_PASSWORD`, `DB_APP_PASSWORD`, `JWT_KEY` and `ADMIN_PASSWORD`. From the bundle, `BARAKO_TAG` already
defaults to the bundle's release, so you change it only to deploy another one. The `DOMAIN_API` record
must resolve before you start the stack, because Caddy requests a certificate on first boot. The console moved to its own
repository, so there is no second domain to point here any more.

Delivery-specific things to get right at this point:

- **`FRONTEND_ORIGINS` is the client's site origin**, not yours. Add every origin that will call the
  delivery API from a browser, including a staging one.
- **Set `APP_BASE_URL` and `ALLOWED_HOSTS`** in `.env` (the keys are `App:BaseUrl` and
  `AllowedHosts`; both compose files pass them through). They are the pair that stops a caller
  choosing the origin of the links the API hands out, because the `Host` header is written by whoever
  sent the request. With neither set, the RSS feed, the sitemap and the OAuth start and callback
  endpoints answer 503, and the API log names the setting. From 6.0.0 the API also refuses to
  start in Production when `AllowedHosts` is `*` or empty. A Kubernetes `httpGet` probe sends the pod IP as `Host`, so a real hostname
  list makes probes 400 unless you add a `Host` header to the probe.
- **Set `FEEDS_SITE_URL` to the client's site**, not to the API. The feed prefers `Feeds:SiteUrl`
  over `App:BaseUrl` for the links in each item, and a reader following one should land on the
  client's page rather than on a JSON endpoint. A tenant whose published `site` entry has a `Url`
  links to that instead, so several clients on one API each get feeds and sitemaps pointing at
  their own site; `Feeds:SiteUrl` is the fallback for a tenant that sets none.
- **Any current tag runs on amd64 and arm64.** Every image tag from `4.0.0` on carries both, and
  the release workflow refuses to publish a tag that is missing one. The `3.21.0` tags are amd64
  only. Check an older tag with
  `docker buildx imagetools inspect ghcr.io/baryodev/barako-cms:$BARAKO_TAG | grep Platform`.
- **Restore a backup before there is data worth keeping.** `db-backup` dumps nightly to its own
  volume, separate from Postgres's, and the script checks the exit code, proves the archive
  decompresses and enforces a minimum size before rotating.
  [backup-and-restore.md](backup-and-restore.md) is the procedure. A backup nobody has restored is
  not a backup.
- **Consider `Tenancy:DatabaseEnforcement`** on a multi-client deployment. Off, which is the default,
  a slipped application-layer filter has nothing underneath it. On, Postgres row-level security stops
  one tenant's session reading another's even when the filter is missed. It is not a settings change:
  it needs a connection role that is not a superuser, since a superuser bypasses row-level security
  entirely. [tenancy-at-the-database.md](tenancy-at-the-database.md) has the steps and the two limits.

## 8. Handover

### What you hand the client

- **The admin URL and their own account.** They sign in with the emailed code, or with a password a
  SuperAdmin set for them.
- **A role that is theirs.** Content permissions for their content types, no system capabilities.
- **The delivery API base URL and their content type names.** That is the whole contract their site
  depends on.
- **A content export.** `GET /api/config/export?sections=contentTypes,contents` is one JSON document
  of their content types and content. Handing it over on day one is what makes "you own your
  content" checkable rather than a claim, and it is the same document that would seed a copy
  somewhere else. The entries need the `export_content` capability, which the seeded `Admin` role
  holds and `SuperAdmin` satisfies, on top of `manage_config`. A
  client-facing role reaches it only if you grant it both, so decide whether they export
  on demand or you run it for them.
- **Where their data lives and what the backup story is.** Nightly Postgres dumps, no point-in-time
  recovery, and no measured RPO or RTO. Say the numbers you do not have.

### What stays yours

- **The `SuperAdmin` account.** It bypasses content permissions everywhere, holds every system
  capability, and is the only role that can create tenants, read the user list, reset another user's
  password and erase content. On a shared deployment it also reaches every other client, so it is not
  a credential to hand over.
- **Deployment configuration.** `JWT_KEY`, `Secrets:Key`, the database password, the domains, the
  email provider credentials. `EmailSettings` is a deployment-wide document, not a per-tenant one, so
  one mail provider serves every client on the instance. A client wanting mail from their own domain
  needs their own deployment.
- **`SystemSetting`** is deployment-wide too. Settings are not per tenant.
- **Upgrades.** Schema migrations run on start. Pin `BARAKO_TAG` and move it deliberately. Read
  [upgrading-to-4.0.md](upgrading-to-4.0.md) before moving to 4.0, which does not boot without its
  migration.

### The conversations to have before you sign anything

- **Erasure.** `Erasure:Mode` defaults to `Delete`: `DELETE /api/contents/{id}/erase` removes the
  item's events, its stream and its document in one transaction, and it is SuperAdmin only. `None`
  disables the path for a deployment that has decided its content holds no personal data, and needs
  an explicit acknowledgement to start. `CryptoShred` is not implemented and selecting it fails at
  startup rather than pretending. The audit trail is a second erasure surface, and it is unresolved:
  entries carry an actor username and the chain hashes each entry over its predecessor, so removing
  one breaks the tamper-evidence.
- **What a shared database means.** The honest trade-off is that a serious bug's blast radius is
  every tenant. Database-per-tenant is the same Marten API and is the escape hatch for anyone who
  needs isolation a bug cannot cross, but nothing here has been exercised that way.
- **Compliance.** No SOC 2, no ISO 27001, no third-party penetration test, no SLA.
  [compliance-posture.md](compliance-posture.md) states all of it on one page, which is faster than
  an unanswered email.

## 9. Choosing modules, and what it costs to change later

Modules are optional NuGet packages layered on the core. Two ways to run them.

**The suite image** (`ghcr.io/baryodev/barako-cms`) ships every module except `BarakoCMS.Kubernetes` and each stays off or on a
mock until its keys are set. Turning one on is adding environment variables and restarting. This is
the default and the cheap answer: an empty but valid `.env` boots a working CMS you can grow into.
`BarakoCMS.Kubernetes` (cluster status at `GET /api/monitoring/k8s`) is not in it, so the cluster
client stays out of the image. To have it, run your own host as below and add
`dotnet add package BarakoCMS.Kubernetes`.

**The lean core** (`ghcr.io/baryodev/barako-cms-decaf`) ships nothing, and you reference the modules
you want from your own host. The package reference plus a restart is the install:

```sh
dotnet add package BarakoCMS.Files
dotnet add package BarakoCMS.Email.Smtp
```

```csharp
builder.Services.AddBarakoCMS(builder.Configuration);
var app = builder.Build();
app.UseBarakoCMS();
await app.ApplyMartenSchemaAsync();
await app.RunBarakoModuleSeedersAsync();
```

`ApplyMartenSchemaAsync` creates the schema, and before that it checks the database role: outside
Development the host refuses to start as a superuser, unless `Database__AllowSuperuser=true`. A host
that leaves the call out has the same check run as it starts.

`AddBarakoCMS` finds every module in the application's dependency context, and
`BarakoCMS:Modules:Enabled` decides which of them run (`BarakoCMS__Modules__Enabled=Files,Email.Smtp`).
Unset, every referenced module runs and the API logs one warning saying so; an empty string is core
only. A host that wants to name its modules by hand puts `modules.Add(new BarakoCMS.Files.FilesModule())`
in the `AddBarakoCMS` callback; discovery skips a type the host already added. See `MODULES.md`.

Adding a module later is cheap in both shapes. A module's configuration is its own `Modules:{Name}`
section, its schema is created on start, and its seed is idempotent and runs every boot. Removing one
is the harder direction, because its documents stay in the database and nothing reads them any more.

The expensive decisions are the ones that are not modules at all:

| Decision | Reversible? |
| --- | --- |
| `eventSourced` on a content type | No, and it is recorded against the name, so recreating the type does not clear it |
| Event store tenancy style | No. Changing it on an existing store is not a live migration |
| A field name, field type or reference target, once entries exist | No update endpoint |
| Public delivery on a type | Yes, `PUT /api/content-types/{name}/public-delivery` |
| A field's sensitivity | Yes, but lowering it is a retroactive disclosure and requires acknowledgement |
| Which modules are installed | Yes, adding is cheap |

## 10. What is not solved yet

A delivery document that overstates is worse than none. These are the gaps as the code stands, not as
the roadmap describes it.

### Anyone who can reach the API can create an account on it

`POST /api/auth/register` is anonymous, rate limited to five an hour per address, and there is no
setting that turns it off. `Auth:RequireEmailVerification` gates whether the new account has to
confirm its address; it does not gate whether the account gets made. The account lands with the
`User` role, so it reads nothing an anonymous caller could not already read, but it is a row in the
client's user list that the client did not put there.

If the delivery API is public, say so before handover rather than after the client finds accounts
they did not create. Putting `/api/auth/register` behind the reverse proxy is the answer available
today.

### Two administrative surfaces reach past the tenant

Both are reachable by the seeded `Admin` role, which is why section 5 says not to give it to a
client's staff.

**`POST /api/users/{userId}/roles` writes a global role.** `User.RoleIds` is global, and effective
roles are the union of that and the caller's membership roles in the current tenant, so a role
assigned there applies in every tenant. It is gated on `manage_user_membership`, which `Admin` holds
by default. It does refuse the SuperAdmin role id to a caller who does not already hold SuperAdmin,
and it takes only a platform role: a role a tenant owns is a 400.

The tenant-scoped way to grant a role is `POST /api/tenants/members` and
`PUT /api/tenants/members/{userId}`, which write only `Membership.RoleIds`. Prefer those on a shared
deployment: a role granted globally follows the user into every tenant they belong to, which is
rarely what a client-facing role is meant to do.

### Things a client site usually wants that do not exist

Shorter than it was. SEO fields (#111), URL redirects (#112), content-type blueprints (#109),
webhook deliveries (#95), the event stream (#96), image variants (#100) and form submissions (#110)
have all shipped since this list was written. See [seo-fields.md](seo-fields.md),
[url-redirects.md](url-redirects.md), [blueprints.md](blueprints.md), [webhooks.md](webhooks.md),
[delivery-api.md](delivery-api.md), [image-variants.md](image-variants.md) and the
[BarakoCMS.Files README](../BarakoCMS.Files/README.md).

- **No starter frontend templates** (#188). `examples/blog-starter` is a worked example, not a
  template you clone.
- **No localization** (#98). One entry is one language.
- **No media library screen the client can use.** The Files module stores and serves bytes, and the
  image variants behind it shipped (#100), but there is still no browsing or picking screen in the
  console. Uploading takes the `upload_files` capability, so a client editor can be granted it
  without a role that reaches further than their content.

### Things about the delivery path itself

- **No pinned client generator and no .NET client** (#183, #186). The OpenAPI document is generated
  and correct; what to run over it is not decided, and nothing notices when a generated client stops
  matching the API (#187).
- **No API versioning on the public delivery endpoints**, by decision (#107, D14). A breaking change
  to the delivery contract lands only in a major (a security fix excepted) and is announced at
  least one minor ahead;
  [delivery-api.md](delivery-api.md) has the rule. It still reaches every client site at once when
  the major ships.
- **Realtime is off unless you turn it on.** Webhooks (#95) and the SSE stream (#96) both shipped,
  but `Delivery:Events:Enabled` defaults to false and the route answers 404 while it is off, so a
  frontend that caches polls or rebuilds on a schedule until an operator enables it.
- **No preview screen in the admin.** `POST /api/preview` exists and there is deliberately no button
  for it, so preview links are minted by the frontend's own code.
  [delivery-api.md](delivery-api.md) records that as deferred rather than overlooked.

### Things about operating it

- **The TLS path is not covered by CI** (#308). CI resolves every compose file and asserts the
  production one builds nothing, but certificate issuance on a real VM is verified by hand.
- **No CLI** (#169, #345). The seed file and `/api/config` make steps 3 to 5 a reviewable file,
  but applying a changed file to a running instance is still an API call, not a command.
- **No per-tenant email settings.** One provider for the deployment.
- **Tenant branding is a database write.** Domains are set through the API (section 3); a site's identity and theme belong in content (#793).
- **Per-field sensitivity can be set when a content type is created but not edited in barakoBrew.**
  Changing it afterwards is `PUT /api/content-types/{name}/fields/{field}/sensitivity`, called
  directly.

## Related documents

- [multi-tenancy.md](multi-tenancy.md), what is per tenant and what is shared
- [access-control.md](access-control.md), the three permission layers and the capability model
- [delivery-api.md](delivery-api.md), the anonymous read surface in full
- [scheduling.md](scheduling.md), publish, unpublish and sensitivity changes at a set time
- [site-settings.md](site-settings.md), the `site` blueprint a site reads its settings from
- [collection-syncs.md](collection-syncs.md) and [collection-push.md](collection-push.md), content
  kept in step with another source
- [deploy-in-production.md](deploy-in-production.md), the production compose procedure
- [backup-and-restore.md](backup-and-restore.md), and what is not covered
- [configuring-email.md](configuring-email.md), which is a prerequisite for inviting anybody
- [compliance-posture.md](compliance-posture.md), the answers a client's reviewer asks for
- [tenancy-at-the-database.md](tenancy-at-the-database.md), row-level security and its constraints
- [`quickstart/README.md`](../quickstart/README.md), the local instance
- [`examples/blog-starter`](../examples/blog-starter/), the worked frontend
- [MODULES.md](../MODULES.md), the module contract
