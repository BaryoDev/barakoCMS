# Tenant export and import

One tenant out as a single JSON file, and a new tenant made from it. Part of #897.

## Export

`GET /api/tenants/{handle}/export`, for SuperAdmin or a role holding `manage_tenants`.

The file holds:

- `config`: what `GET /api/config/export` writes for that tenant (content types, roles, permission
  rules, workflows, connectors, site settings, forms), so there is one description of each section.
- `contents`: every entry except the `site` entry (that is `siteSettings`), written a page of 200 at
  a time straight to the response. The request does not hold the tenant in memory.
- `contentsWithheld`, `contentsRedacted` and `complete`: entries the caller may not read are left out
  and counted, an entry written with a field their read rules masked or removed is counted as redacted
  (the field is named in its `maskedFields`), and a config section the caller lacks the read
  capability for is named under `config.withheld`. `complete` is false when any of these happened.
- The export is recorded in the audit log before the body starts, so an aborted download still leaves
  a `tenant.exported` entry. Entries are read in id order with keyset paging.

The default tenant cannot be exported, because `default` is a reserved handle.

Not in the file: members and accounts (so no password hash), API keys, mail settings, stored files,
redirects, the audit log, domains, sign-up and sign-in rules. Connector secrets are named, never
written. Generated token fields are left out of entries.

## Import

`POST /api/tenants/import` with `{ "handle": "new-handle", "name": "optional", "bundle": { ... } }`.

- The handle must be new. A handle that exists answers 409 and nothing is written.
- The handle is claimed first as a Suspended tenant, which nothing serves, so two imports of one
  handle cannot both go on. The bundle is then applied through the config engine in one transaction,
  so the caller needs the capability each section asks for, as with `POST /api/config/apply`. Only
  after it committed is the tenant made Active, with the caller as its administrator.
- If the plan, the apply or the activation is refused or fails, the claim is removed, no tenant is
  returned and the plan that explains the refusal is. If the process is killed mid-import the claim
  stays as a Suspended tenant. No route deletes a tenant, so that handle stays taken (409): import
  under another handle, and `PUT` the stale one to Archived so it is not mistaken for a live tenant.
  A retry after a failed activation may be refused (409) because the earlier apply's data is still there.
- Entries need the Portability module (the `contents` section). Without it the bundle is refused.
- At most `Tenants:MaxImportEntries` entries (default 5000) per import.

## Lines in a document

`POST /api/config/apply` stores a type's `lines`, in the spelling
`PUT /api/content-types/{name}/lines` stores. A document that omits `lines` keeps the
stored ones. It cannot clear lines: `PUT /api/content-types/{name}/lines` with `lines: null` does.
An omitted `rules` list clears the rules. Every save checks the lines as they will be stored, so a
document that drops or retypes the total field, or the parent or amount field of a line type the
stored lines name, is refused, and so is one that gives a stored line type lines of its own. Only a fault the
save introduces is refused, so a tenant whose stored lines already have one can still apply its own export.
A document that names one type twice ("Order" and "order") is refused.

## Where a tenant's data lives

One internal list says which tables hold a tenant's rows, how each is told apart from the others, and
how to count it. Export, erase and archive are meant to read it, so none of them has its own idea of
what a tenant owns. Nothing routes to it yet: `TenantDocumentWalker.CountAsync(slug)` returns the
tenant's row count in each place and is called from code only.

Three kinds of place are listed:

- Documents stored per tenant (conjoined). The store knows them, so a new one is listed without anyone
  adding it. Counted through a session opened for the tenant.
- Documents in a table shared by every tenant, with the tenant in the row: `ApiKey.TenantSlug`,
  `AuditEvent.TenantSlug`, roles, memberships, stations, service principals, domains, sign-in tokens,
  pending registrations, per tenant mail, settings and CDN purge rows, idempotency keys (the key opens
  with the slug), failed projection events (`DeadLetterEvent.TenantId`), the `tenants` row itself, and a
  module's own such as `ClientError.Tenant`. Each is declared with the filter that selects the tenant's
  rows. A document keyed by the slug as its id, such as the external sign-in role map, is declared the
  same way.
- Tables that are not documents: the event store, and `barako_number_counters`.

A shared document that holds no tenant's rows (users, tokens, accounts, deployment settings) is
declared as such, with a reason. A mapped document with neither declaration is returned in
`Unregistered` by the walker, and `TenantDocumentInventoryTests` fails until it is declared, so a
type added later cannot be forgotten. A module declares its own through `IModuleSchema.TenantKeyed`
and `IModuleSchema.NotTenantOwned` (see `MODULES.md`). Counting reads the tenant's rows only:
platform rows with no tenant, such as a platform role or the host's default mail row, belong to no
tenant and are in no count.

What the list cannot speak for is returned beside the counts, and a caller that deletes or moves data
has to act on each:

- `Unregistered`: mapped documents nobody declared. Refuse while it is not empty.
- `DisabledModules`: modules that are installed and switched off with `BarakoCMS:Modules:Enabled`. A
  switched-off module registers no schema, so its tables are in no count and not in `Unregistered`,
  and its rows come back when the module is switched on. Refuse while it is not empty, or switch the
  module on first.
- `SkippedLibraries`: libraries discovery left out, either because a type in them could not be loaded
  or because they hold a module but are not marked `[assembly: BarakoModuleAssembly]`. Their modules
  are not registered, so the walker cannot see their tables. Treat it like `DisabledModules`.
- `NotCounted`: stores that can hold a tenant's data and are not counted, each with why: the Wolverine
  envelope and dead-letter tables when `Jobs:Wolverine:Enabled` is on (queued payloads, no tenant
  column), `mt_event_projection_floors` (a sequence number per projection and tenant, no content),
  and the bytes of stored files kept outside Postgres.

`NoUnknownTables` is true when `Unregistered`, `DisabledModules` and `SkippedLibraries` are all empty.
It says nothing about `NotCounted`, which is never empty and is judged separately, so it is not a
go-ahead to erase.

"Not owned by a tenant" is a statement about the table, not about the people in it. `users`, refresh
tokens, one-time codes, second factors and external identities can hold personal data of members who
belonged only to the tenant being erased, and the count does not include them. Removing that data is a
decision for the erase work. A feature flag keeps a tenant's slug in its tenant list after the tenant is
gone, and a tenant made later with the same slug inherits it.

`CountAsync` refuses a slug that is not the default tenant or a valid handle (3 to 40 lower case letters,
digits and hyphens), since rows are stored under the exact string and `Acme` would count zero for a tenant
that has rows under `acme`. The tenant does not have to be registered: a partition written under a slug
with no registry row is counted. The default tenant is counted from Marten's default partition and from
a partition literally named `default`, which the workflow log redaction pass reads for the same reason.

## Still to do under #897

Move, archive and erase; members, API keys by reference, redirects and stored files in the bundle;
a chunked import for tenants over the entry limit. Erase and archive read the list above.
