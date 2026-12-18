# Tenant export and import

One tenant out as a single JSON file, and a new tenant made from it. Part of #897.

## Export

`GET /api/tenants/{handle}/export`, for SuperAdmin or a role holding `manage_tenants`.

The file holds:

- `config`: what `GET /api/config/export` writes for that tenant (content types, roles, permission
  rules, queries, workflows, screens (a dashboard imports with the saved queries it names, which are in `queries`), connectors, site settings, test cases, forms), so there is one description of each section.
  A request is not part of a config document, so a test case may name one the new tenant does not have.
  The case is imported and the plan notes the request.
- `contents`: every entry except the `site` entry (that is `siteSettings`), written a page of 200 at
  a time straight to the response. The request does not hold the tenant in memory.
- `contentsWithheld`, `contentsRedacted` and `complete`: entries the caller may not read are left out
  and counted, an entry written with a field their read rules masked or removed is counted as redacted
  (the field is named in its `maskedFields`), and a config section the caller lacks the read
  capability for is named under `config.withheld`. `complete` is false when any of these happened.
- The export is recorded in the audit log before the body starts, so an aborted download still leaves
  a `tenant.exported` entry. Entries are read in id order with keyset paging.

The default tenant cannot be exported, because `default` is a reserved handle.

Not in the file: accounts (so no password hash, MFA secret, passkey or session), API keys, mail settings, stored files,
redirects, the audit log, domains, sign-up and sign-in rules. Connector secrets are named, never
written. Generated token fields are left out of entries.

## Import

`POST /api/tenants/import` with `{ "handle": "new-handle", "name": "optional", "bundle": { ... } }`.

- The handle must be new. A handle that exists answers 409 and nothing is written.
- The import holds the handle's erase lock from before the claim until the tenant is Active or the
  claim is removed. An erase of that handle while it runs is a 409, and an import of a handle whose
  erase holds the lock is a 409 too (see Erase a tenant).
- The handle is claimed first as a Suspended tenant, which nothing serves, so two imports of one
  handle cannot both go on. The bundle is then applied through the config engine in one transaction,
  so the caller needs the capability each section asks for, as with `POST /api/config/apply`. Only
  after it committed is the tenant made Active, with the caller as its administrator.
- If the plan, the apply or the activation is refused or fails, the claim is removed, no tenant is
  returned and the plan that explains the refusal is. If the process is killed mid-import the claim
  stays as a Suspended tenant, and that handle stays taken (409) until `POST /api/tenants/{handle}/erase`
  removes it (see Erase a tenant). Or import under another handle, and `PUT` the stale one to Archived
  so it is not mistaken for a live tenant.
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
what a tenant owns. `TenantDocumentWalker.CountAsync(slug)` returns the tenant's row count in each
place and is called from code. The one route that reads it is the tenant erase, below.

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
- Tables that are not documents: the event store, `barako_number_counters`, and the AI module's
  `barako_ai_embedding_vectors_<N>` tables (one per embedding dimension, made when the module starts).
  The last is listed by name prefix, so a dimension made after the list was read is counted and erased
  too, and a host without the module has none to count.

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
decision for the erase work, and the erase leaves them (see Erase a tenant). A feature flag keeps a tenant's slug in its tenant list, so the
feature flags module removes it when the tenant is erased (see Erase a tenant).

`CountAsync` refuses a slug that is not the default tenant or a valid handle (3 to 40 lower case letters,
digits and hyphens), since rows are stored under the exact string and `Acme` would count zero for a tenant
that has rows under `acme`. The tenant does not have to be registered: a partition written under a slug
with no registry row is counted. The default tenant is counted from Marten's default partition and from
a partition literally named `default`, which the workflow log redaction pass reads for the same reason.

## Erase a tenant

`POST /api/tenants/{handle}/erase` with `{ "confirm": "<handle>" }` removes a tenant and every row that
carries its id or slug, in the places the list above names, plus four it handles by name: the bytes of
stored files (through `IFileStore.EraseAllAsync`, bytes first and then the record, so a failed delete
leaves the record that names them), the event streams, the `mt_event_projection_floors` rows, and what a
module keeps on rows that are not the tenant's (`ITenantEraseCleanup`, see MODULES.md). Nothing of the
tenant is left to find with `TenantDocumentWalker.CountAsync` except the tenant's own row, kept as a
tombstone (below), and another tenant's counts do not change.

Who and when:

- The caller needs `manage_tenants` from one of their own global roles (or SuperAdmin). A SuperAdmin
  membership inside the tenant is not enough. See `docs/access-control.md`.
- `confirm` has to be the handle exactly as it is in the route. The route has to be the handle in lower
  case with no spaces around it. A missing or different value, or a padded or upper case route, is a 400.
- The default tenant is a 400. A tenant that does not exist is a 404.
- A deployment running `Erasure:Mode=None` has no erasure path, so it refuses a tenant erase with a 409 too.
- The tenant has to be switched off first: `PUT /api/tenants/{handle}` with status `Suspended` or
  `Archived`. An Active tenant is a 409. A save and an erase of one tenant take the same lock, so a `PUT`
  while an erase runs is a 409, and so is one after it has started. An import of the handle takes the
  same lock, so an erase cannot start while the import runs. If a write still switched a tenant back
  on after its erase began (a seed file, say), the next call switches it off again before removing anything.
- The erase refuses with a 409 that names each reason while the list reports `Unregistered`,
  `DisabledModules` or `SkippedLibraries`, or a `NotCounted` store the erase does not handle, or while
  the file store in use does not implement `EraseAllAsync`. Nothing has been deleted when it refuses.
  Today the uncounted case is the Wolverine envelope and dead-letter tables, which have no tenant column,
  so an erase with `Jobs:Wolverine:Enabled` on is refused until work is run on the default job runner. It
  never guesses.

How it runs:

- Rows go in batches of `Tenants:Erase:BatchSize` (default 500), one transaction per batch, and the count
  of a batch is what its delete statement removed.
- A lock per tenant (a Postgres advisory lock) stops two erases of one tenant at once. The second gets
  409. A host behind a transaction-mode pooler, where the lock cannot hold, is refused. The lock is checked
  before every batch and right before the last commit, and a lost lock is a 409 that says so, with nothing
  written for the commit.
- One call removes at most `Tenants:Erase:MaxRowsPerCall` rows (default 50000). It then answers 202 with
  `complete: false`, the counts so far and `remaining`, the tables not yet confirmed empty. Call again to go on.
- A stored file whose bytes cannot be removed stays, with its record. The others in the batch are
  removed, the call goes on, and the answer is 202 with the ids in `failedFiles`. Calling again tries
  those files again. The erase is not complete while one is left, and the tables a file store leaves
  (`StoredFile`, `FileBlob`) are only swept after every file went.
- The record of how far it got is the `Erasure` member of the tenant's own row. A call that crashed or
  was cancelled is finished by calling again: every step removes what is there. The call only finishes
  once it counts the tenant at zero everywhere, so a row written meanwhile is found and removed, or the
  answer is 202.
- No background pass (the workflow runner, the outbox sender, the build hook and retention sweeps, the job
  storage, the async projection) lists a tenant whose erase has started. A run one of them claimed before
  that finds its rows gone and writes nothing.
- Before its settings go, the CDN is asked once to purge everything of the tenant (the tenant tag, one
  call). If the provider refuses or cannot be reached, the erase goes on and `warnings` says so: the
  tenant's cached copies then stay on the CDN until they expire. A tenant with no purge setup sends nothing. Purging is then switched off for the tenant, because the erase's own deletes would otherwise each queue a pending purge row.
- The last commit writes the tombstone and one `tenant.erased` audit row together. It is in the
  platform's audit (the default tenant's), not the erased tenant's, with the handle as its target and
  rows removed per table in `metadata.counts`, under an id made from the handle and the start time, so a
  call that finishes twice writes one row. It holds counts only, no entry data. The tenant domain map,
  the private site cache and the permission cache are cleared. The tenant is counted once more after the
  commit, and a row found then reopens the erase (202).

The tombstone:

- The tenant's row is the one row an erase keeps. It holds the slug, the status `Erased` and the counts
  of the erase, and nothing else (the name, domains, sign-in policy and account link are cleared).
- It is kept so that every request to the slug is refused by the tenant status check that already
  runs in every tenancy mode, with no new code on the request path, and so that a late write cannot make
  the slug look free. Without it a write racing the erase would leave rows under a slug nobody serves and
  that a later tenant of the same handle would inherit.
- A tombstone is not a tenant any more, so it is left out of `GET /api/tenants` and every count over tenants, and `PUT /api/tenants/{handle}`, the domain verify route and the export answer 404 for it. `Erased` cannot be sent as a status. Only the erase route, `POST /api/tenants` (which replaces it) and the request refusal see it. A later
  `POST /api/tenants/{handle}/erase` on it sweeps again, with a new record and a new audit row.
  `POST /api/tenants` and `POST /api/tenants/import` with the handle replace the tombstone with a new tenant (the row's id is kept, and a refused import puts the tombstone back). While an erase is still under way, both answer 409 and say so.
- A seed file (`Seed:File`) leaves a tenant that is being erased or was erased alone, with a warning.

What it leaves:

- `users`, refresh tokens, one-time codes, second factors and external identities. They are kept per
  person, not per tenant, and a person may belong to other tenants. Removing a person is a decision
  about that person and is not made here. People whose only membership was this tenant keep their email
  and password hash: the response counts them in `peopleKept` (counted before the memberships go, and kept
  on the tombstone), so an operator can see how many and decide.
- Rows in a partition that has no tenant row. The erase starts from the registry row, so it answers 404
  for a handle nobody registered.
- Copies on a CDN, when the purge above failed or the tenant had no purge setup.
- Backups. Rows are gone from the database and not from a backup taken before.

## Full export

`POST /api/tenants/{handle}/exports` starts a job that writes every row the list above counts for one
tenant, plus the bytes of its files, into one zip archive. It is the same list the erase removes, so
what an erase deletes can be exported first, and `TenantExportTests` fails when the two drift.

It is off until `Tenants:Export:Directory` is set (see `docs/configuration.md`). With no directory the
four routes answer 409 "not configured". With more than one replica the directory has to be a volume
every replica mounts, the way the backup job's volume is.

Who: the caller needs `manage_tenants` from one of their own global roles, or SuperAdmin, checked again
on every call, download included. A tenant's own admin, and a SuperAdmin membership inside the tenant,
are refused (403). The default tenant is a 400. An unknown or erased handle is a 404.

Routes:

- `POST /api/tenants/{handle}/exports` with `{ "includeAudit": false }` answers 202 with the job. It is a
  409 when an export of the tenant, or more than `Tenants:Export:MaxRunning` (default 1) on the
  deployment, is queued or running, when an erase has started, when the list reports `Unregistered`,
  `DisabledModules` or `SkippedLibraries` or a source with no export policy, when the estimate is over
  `Tenants:Export:MaxBytes` or the free space on the volume, and when the export is not configured.
- `GET /api/tenants/{handle}/exports/{id}` answers the state (`Queued`, `Running`, `Completed`, `Failed`,
  `Expired`), rows done and total per source, bytes, `expiresAt`, the SHA-256 of the archive and, on a
  failure, a fixed sentence. Never an exception's text. A job of another tenant is a 404.
- `GET /api/tenants/{handle}/exports/{id}/download` streams the zip. It is a 409 until the job has
  finished and a 410 once it is expired. There is no Range support. Each download is audited.
- `DELETE /api/tenants/{handle}/exports/{id}` removes the file and marks the job Expired. On a job that is
  still queued or running it cancels it. The tenant erase refuses while an export of the tenant is queued
  or running.

The archive, `<handle>.tenant-export.zip`, is written entry by entry to a temporary file and never held
in memory:

- `manifest.json`, written last. It has `format` (`barako.tenant-export`), `formatVersion` (1),
  `coreVersion`, `apiContract`, `exportedAt`, the tenant, `consistent`, `sources` (name, document type,
  key kind, rows and the parts with row count, bytes and SHA-256), `notExported` (source, rows, reason),
  `redactedFields` (type, field, rows), `files` (count, bytes, missing), `order` and `entries`, the
  size and SHA-256 of every other entry. The job also stores the SHA-256 of the whole zip.
- `data/<source>/part-0001.ndjson` and so on: one stored JSON document per line, as the database holds
  it, so it is the document and not a second schema. A part closes at `Tenants:Export:PartMaxBytes` or
  `Tenants:Export:PartMaxRows`, so an import can read it as a stream.
- `members.ndjson`: a projection of each membership joined to its person (user id, email, display name,
  role names, status, profile). Never the user row, so no password hash.
- `files/<id>`: the bytes of each stored file (originals, not resized copies), written by the Files
  module through the tenant's own storage. A file whose bytes are gone is named under `files.missing` and
  the export goes on.

What is not in it, each counted in `notExported` or `redactedFields` with its reason:

- Secrets, in clear and as ciphertext. Ciphertext under this host's key ring is of no use to the
  recipient and is still key material. Connector secrets, the S3 block of the storage settings, mail
  and CDN purge credentials, domain verification tokens, API key and station hashes and the protected
  values of the tenant settings are left out. A workflow step's credential-named parameters are left
  out at every depth of a branch and in compensations, by the rule `GET /api/config/export` uses, and
  a top level one keeps its name with an empty value. Runs and logs lose the credential-named values they
  recorded, and a run's callback keys. A connector's `SecretKeys` name what to enter again. A connector
  setting with a credential-looking name is blanked even when it is not one (a `TokenUrl`), and counted.
- Token fields. A field of the `token` type is a credential for its entry, so the value is removed from
  `Data` of every entry, for types the tenant defines and for types its account shares, and counted as
  `Data (token field)`. An import mints new ones, so a printed claim link or a QR code made from an old token
  stops working. An entry whose content type has no definition stops the export, because its token fields
  cannot be told from data.
- The S3 block of the storage settings goes whole, bucket and region included, so the target enters it again.
- One time codes, sign-in links and challenges, passkeys, pending registrations, idempotency records,
  outbox messages and delivery logs, queued jobs, failed projection events, share links and the replay
  guards of links. Platform roles, tenant accounts, users and host settings belong to no tenant's rows.
- The event history (content versions). The documents hold the current state, and an import starts the
  history fresh: each imported entry gets a stream of its own (see "Entries" under "Import an archive"). The
  manifest counts the streams under `notExported`.
- The AI module's `barako_ai_embedding_vectors_<N>` tables. Each row is an embedding computed from an entry's
  text, so the entry in the archive already holds what the vector came from, and indexing again on the
  target makes them. The manifest counts them under `notExported` as one source named
  `barako_ai_embedding_vectors_*`, over every dimension, and a host without the module counts none.
- The AI module's reindex jobs (`ReindexJob`, kept in `mt_doc_ai_reindex_jobs`). A job is a record of one indexing run
  over derived data, and indexing again on the target makes a new one. The manifest counts them under `notExported`.
- The audit log, unless the request says `includeAudit`. It holds other people's addresses and actions, and
  its hash chain cannot be replayed on import. The export's own audit rows (`tenant.export.requested`,
  `.completed` or `.failed`, `.downloaded`) are always written, in the exported tenant's audit, with job id,
  counts, bytes, hash and caller and no data.

Every document type has an export policy declared next to its entry in the list (`Include`,
`Include` with fields dropped or a redactor, or `Exclude` with a reason). A source with none makes the
export refuse, and `TenantDocumentInventoryTests` fails for it. A module declares its own with
`IModuleSchema.TenantExport` and writes bytes it keeps outside the database through `ITenantExportContributor`
(see `MODULES.md`).

`consistent` is false when the tenant was Active at any point of the run, because it kept changing while it
was read. It is true only when the tenant was Suspended or Archived for the whole run, which is how to take a
copy that is a point in time. Exporting an Active tenant is allowed so a client can be moved without
downtime.

How it runs: a `TenantExportJob` document and a command on the job queue, like the import job. Rows are read
a page of `Tenants:Export:BatchSize` (default 500) at a time by key. The cursor of each source is saved
with every closed part, so a job that stopped anywhere goes on from its last closed part and writes no line
twice. A run works for half the queue's lease and queues itself again. A run that fails is retried by the
queue up to `Jobs:MaxAttempts` times on one queue record, and the job says so in `message` meanwhile. A run
the queue cancels at the lease counts as a failed attempt, as a graceful restart does, and a process that is
killed is not counted. The count starts again when a run queues the next one, so a run that closes a part
and then fails does not clear it. The last failure ends the job as `Failed` and removes its files. A part is
written whole, so one part has to close inside the lease: a part that is slower than that is cancelled
before it closes, and `Jobs:MaxAttempts` such runs in a row fail the export. The job stops with a fixed message
when the archive would pass `Tenants:Export:MaxBytes`, and a partial archive is never offered. A sweep
removes archives after `Tenants:Export:RetentionHours` (default 24), fails a job that never finished, and
removes temporary archives and work folders that nothing has written to for a day, unless their job is
queued or running.

Secrets are left out by name and by type, not by looking at values. The limit: a credential typed into a URL, a
path template or a body template is not looked for and is written as stored. That covers `Connector.BaseUrl`,
`CollectionSync.FeedUrl`, `RequestDefinition.PathTemplate` and `BodyTemplate`, and any entry data a person
filled with a secret in a field that is not a `token`. Keep credentials in connector secrets, and read an
archive of a tenant that did not before it leaves your hands.

The archive is the tenant's data: content, members and, when asked, the audit log with other people's
addresses. It is not encrypted. Handle it like the database. Send it over TLS, keep it off shared
drives, and delete it with `DELETE` when it has been collected.

## Check an archive

`POST /api/tenants/{handle}/imports/check` reads an export archive and says what an import of it into the
handle would write and skip. It writes nothing except one audit row, `tenant.import.checked`, in the
platform's audit with the handle, the file name, the counts and the caller. It is the first part of the
import: the archive is read, checked and planned here, and the rows are written by a later part.

It is off until `Tenants:Import:Directory` is set (see `docs/configuration.md`), and answers 409 "not
configured" until then. Copy the archive into that folder and name it in the body:

```json
{ "file": "acme.tenant-export.zip" }
```

The file is a bare name of letters, digits, dot, dash and underscore, ending in `.zip`, at most 200
characters. It is resolved inside the folder, has to be a regular file and not a link, and is opened read
only. A bad name is a 400, a missing file a 404. The caller needs `manage_tenants` from their own global
roles, or SuperAdmin, as for the export. The default tenant and a handle that is not valid are a 400. The
handle does not have to exist. The route takes no idempotency replay, because a check has to read the file
as it is now.

What is read, in this order, and what it costs:

- The place, size and entry count of the zip directory come from the end of the zip (ZIP64 aware), and a ZIP64
  marker with no valid ZIP64 record is refused. More than 1,000,000 entries, or a directory larger than a
  million headers could take, is refused. Then the real headers are counted with a fixed buffer, so a count the end
  record understates is refused before the directory is loaded.
- Every entry name has to be `manifest.json`, `members.ndjson`, `data/<folder>/part-NNNN.ndjson` or
  `files/<id>`, made of letters, digits, dot, dash and underscore with one slash between segments, at most
  200 characters, and no two names may be equal without regard to case. One bad name refuses the archive
  before any entry is opened.
- Only `manifest.json` is read, up to `Tenants:Export:PartMaxBytes`, with a JSON depth of 32. Nothing is
  extracted to disk and no part or file is read. The declared sizes of the entries must add up to no more
  than `Tenants:Export:MaxBytes`, so an archive this host could export it can check.
- A check reads the archive on a pool thread and holds the entry list in memory. An archive at the entry cap
  takes about 800 MB and a few seconds, so run one check at a time on a small container. A file of no
  length, or a pipe, is answered as not a zip and never opened.

The manifest has to be the shape this build writes: `format` is `barako.tenant-export`, `formatVersion` is
not newer than this build's, `coreVersion` has the same major as the host and is not newer in major.minor,
the handle is a valid handle and the one in the route, the partition id is the one that handle gives, every
part is at the path its source name gives and listed among the entries, and the entries equal the zip
directory by name and size. A refusal is one fixed sentence in `refusals` (at most 50). It never holds a
line of the file, an exception message or a path on disk, and a name taken from the file is cleaned and cut
to 200 characters before it is shown.

This host decides, not the file. A source in the manifest that this host does not map is listed in
`unknownSources` and refused: it belongs to a module the target does not run. A source this host skips is
under `willSkip` whatever the file says about what it holds, and a source the file writes as stored where this
host projects it, or the reverse, is refused, skipped or not. A row count over 1,000,000,000,000 is refused and shown as that number. The decisions are in `CoreTenantImportPolicies`:

- Skipped: API keys, service principals and stations (their secrets are not in the archive and an import mints
  none), tenant domains (hostnames belong to DNS and are unique across tenants), the audit log (its hash chain
  cannot be replayed) and the export jobs.
- Applied in part: the tenant row (its name and branding).
- Only when finished: workflow runs, field changes and import jobs, since a running one describes work that
  is not running on the target.
- Members are skipped unless the request sets `importMembers` (see Members below). Stored files are imported when this host's file store can import them (see Files below), and skipped with the reason "this host's file store cannot import files" when it cannot.
- Everything else the export writes, including each module's documents, is imported as stored.

The writer refuses a row that reaches past the handle, whatever the plan says. A role is refused (the job fails with
"A row of the archive is a role that reaches past its handle, or a group that grants one, and an import never writes
it.", and the chunk commits nothing) when it is flagged platform, has a built in id or name, carries a platform
capability or the wildcard. A role is never cleared and written instead. A group is refused when it names SuperAdmin or
a role that carries a platform capability. A workflow definition is written with no last saver, so its scheduled runs
act as nobody (as a definition written by a config file does). A finished workflow run is written with no user to act as and
marked `Imported`, and a run marked so is never attempted again: the retry route answers 409, and the runner fails any attempt of it
with a fixed sentence before the step is built, because a run with no user reads as nobody and judges no rights. A property the export drops (a mail key, a CDN token, the protected values of the settings) is dropped
again from a file that carries it, and the job counts them under `secretFieldsBlanked`. A tenant setting value goes through the rules of `PUT /api/tenant-settings` (an email address of one mailbox, an https URL, at most 2048 characters): a value that breaks one fails the job with "A tenant setting in the archive is not a value this host accepts." and no value text. A value of a key no enabled module declares for a tenant is left out and counted under `settingsValuesDropped`.

The answer holds `format`, `formatVersion`, `archiveCoreVersion`, `hostCoreVersion`, the tenant's handle,
name and status, `consistent` (false when the tenant was Active while it was exported, a warning and not a
refusal), `includesAudit`, `handle` with `matchesPath` and `state`, `willImport` and `willSkip` with rows,
`unknownSources`, `files` (count, bytes, missing), `members`, `refusals` and `canImport`. The state is `Free`,
`Erased` (a tombstone, which an import replaces), `BeingErased` or `Taken`, by the rules `POST /api/tenants/import`
uses. `canImport` is true only with no refusal, a handle that is `Free` or `Erased`, and an archive of the
handle in the route.

The plan is advice. The tenant row can appear between the check and an import, so an import repeats every
check under the handle's erase lock. `TenantImportCheckTests` and `TenantImportPolicyTests` cover the rules above.

## Import an archive

`POST /api/tenants/{handle}/imports` starts a background job that writes the rows of a checked archive into the
handle. `GET /api/tenants/{handle}/imports/{id}` reads the job and `DELETE /api/tenants/{handle}/imports/{id}`
cancels it. All three need `manage_tenants` from the caller's own global roles, or SuperAdmin. A tenant admin and a
SuperAdmin membership inside a tenant are a 403, and the default tenant and a handle that is not valid are a 400. The
body of the start names the file in `Tenants:Import:Directory` and says whether workflows keep their exported
state:

```json
{ "file": "acme.tenant-export.zip", "enableWorkflows": false, "importMembers": false }
```

`importMembers` is optional and false by default. An import without it behaves as it did before the option existed,
and the check route takes the same field so its plan says what a start with it would do.

The start answers 202 and the job runs. When `Tenants:Import:Directory` is not set the import is off and the start
answers 409 before it claims anything.

What a start does, in order, and stops at the first refusal with nothing claimed:

- It is 409 when `Tenants:Import:Directory` is not set, or when another start
  holds the start lock ("Another import is being started. Try again in a moment.").
- The file is a bare name, a regular file in the folder and not a link. A bad name or a link is a 400, a missing file a 404.
- One import runs at a time on a deployment. When one is queued or running, the 409 names its handle and job id.
- The handle's erase lock is taken. A held lock is a 409, and so is a handle that is taken by a tenant or being
  erased. A free handle and the tombstone of an erased tenant can be imported into.
- A deployment that could not erase the handle later refuses the start (`Erasure:Mode=None`, or a place that can hold
  rows and is unknown here), because a failed import is recovered by an erase.
- The archive is planned as `imports/check` plans it. When this host refuses it, the 409 body is that plan, so every
  refusal shows.
- The claim, the job, the first queued run and the audit row `tenant.import.requested` are saved together, and the
  answer is 202 with the job. The claimed tenant is `Suspended`, which nothing serves. A start with an idempotency key
  that was used before runs again and answers 409 for the handle it took, because the route takes no replay.

The job holds `state` (`Queued`, `Running`, `Completed`, `Failed`, `Cancelled`), `phase` (`Verify`, `Write`,
`Activate`), the file name, `enableWorkflows`, `consistent`, the times, rows done and total, per source `name`,
`total`, `done`, `partsDone`, `partsTotal` and `finished`, `willSkip` with the reasons, `skippedRunning` counts,
`warnings` counts and a fixed `message`. It never holds a path, an exception's text or a line of the archive. A
job is read from the partition of the handle in the route, so the id of another handle's import is a 404.

The job reads every part against the manifest before it writes a row, then writes in chunks of
`Tenants:Export:BatchSize` rows or `Tenants:Export:PartMaxBytes` bytes, each committed with its place in the part.
When every row is in, the handle becomes `Active` and the caller its administrator. Check and start cannot see a
part that is damaged, because that needs a read of the whole archive, so a damaged archive is found by the job and
leaves a claimed, empty handle to erase. The limits are the export's own, `Tenants:Export:*`.

If a job fails or is cancelled, the handle stays `Suspended` with what was written. It cannot be switched Active,
and neither export route reads it, until it is erased. Erase it with `POST /api/tenants/{handle}/erase` and import
again. Copy the archive into the import folder before you erase: the erase removes the handle's export folder,
finished archives included.

`DELETE` cancels a job that is queued or running, and answers 200 with the job. It also cancels a job whose queue
record is gone (a record the queue drops after 24 hours), which is how to free the one import slot and the handle's
erase: the symptom is a job that stays `Queued` or `Running` for good, and a start or an erase that answers 409
with its id. A job that has finished, failed or been cancelled answers 409, and its record stays until the handle
is erased. While a job is queued or running, the handle's own update, email and site mode routes, both export
routes and the erase answer 409.

Audit rows go to the platform's audit and not the handle's, so they survive the erase that follows a failure:
`tenant.import.requested`, `.completed`, `.failed` and `.cancelled`, each once per job, with the job id, file name,
counts, `consistent`, `enableWorkflows`, `importMembers`, the manifest hash and `requestedBy`. The actor of `.cancelled` is the person who cancelled,
which can be another administrator than the one who started the job. They hold no name, text or row from inside the
archive.

Entries. Each imported entry is written in the chunk's own transaction with a stream of events, the smallest list whose
fold is the stored row: a `ContentCreated`, and a `ContentScheduled`, `ContentSensitivityScheduled`, `ContentTransitioned`
(named `imported`) and `ContentUpdated` only where the row needs one to hold its schedule, its lifecycle state, its updated
time or its last modifier, and a `ContentFieldChanged` for a rollup recount time. So an imported entry can be edited and
rolled back through the API, its history lists, and an event sourced type can be rebuilt from it. The history before the
import is not in the archive. Every event carries the header `barako.import` with the job id. The workflow projection
returns at once for such an event, so an import starts no workflow run per entry, whatever `enableWorkflows` says. On a
host with a node id, each event also takes the next origin number of that node, and the counter of the series moves with it.
A deployment with `EventSourcing:DocumentTypesAppend` off gets a stream only for an event sourced type, as the content
writer appends, because a stream no later write appends to would stop at the import. An entry with no created or updated
date ends the job. A chunk of entries is cut at a quarter of `Tenants:Export:PartMaxBytes` of lines, because the data of an
entry is held in its row and in up to three events. A content type definition is taken as stored, except that a token
field it leaves Public is raised to Hidden, as the type validator does.

Tokens. The value of a field of the `token` type is new on import. The archive carries none, and a value that a file has
under such a field is not kept: a new one of the length the field sets replaces it, and no two entries of a run share one.
An entry whose content type has no definition on the target is written as it is stored and counted under the warning
`entriesWithoutType`.

Workflows. An imported workflow definition has no saver, and a definition with no saver acts as nobody, which judges no
rights. So an imported definition is marked and starts no run, on an event, a clock, a manual start or a fan out step,
until a person saves it once through the workflow routes (or applies it in a config document). That save is judged against
the person's rights, records them as the saver and clears the mark. Switching a clock workflow on does the same. A run
of a marked workflow that was queued anyway is refused by the runner with a fixed sentence. `enableWorkflows` still
decides whether the definition is switched on, and the save is what lets it run.

Background passes. A handle that is `Suspended` is listed by the passes that walk every tenant. None of them changes
what the import wrote: the job queue, the outbox, the workflow runner, the build hook sweep, the CDN purge sender and the
rewrap and credential migration passes find nothing of the import's to act on, the retention sweep is covered below, the
redaction pass of workflow execution logs finds none to rewrite because the writer redacts each log as it writes it
(masked parameters, no raw error text, marked redacted), and the workflow projection skips the import header. The scheduled content, rollup and collection sync passes skip a handle that is not
`Active`.

Things to know:

- After a job completes, another node can answer 404 for the new handle for a few minutes. The tenant list and the
  permission decisions are cached for up to five minutes, and only the node that ran the job clears its cache at once.
- A workflow execution log is written redacted: its parameters and error text are masked and it is marked `Redacted`. A
  log that was not marked at the source is marked in a second export, and that is the one difference the round trip
  allows in that source.
- A workflow execution log is written redacted: its parameters and error text are masked and it is marked `Redacted`. A
  log that was not marked at the source is marked in a second export, and that is the one difference the round trip
  allows in that source.
- Retention windows can delete old imported rows at once, as they would on the source: workflow runs, deleted rows and
  webhook delivery rows. Import into a handle you want kept with data inside the windows.
- A module projection over content events sees what the import writes, once entries are imported. That is a matter
  for the module.
- The table is made by `migrations/6.0.0/tenant-import-jobs.sql`, with `rollback-tenant-import-jobs.sql` to undo it.
  The erase and the tenant, email and site mode writes read it, so a host started before the migration fails those
  routes, and `db-assert` fails the deploy.

`TenantImportRoutesTests` covers the routes.

## Members

With `importMembers` set, the Membership source (`members.ndjson`) is written. Without it the source stays in `willSkip`
with the reason "members are imported only when the request sets importMembers", and the job writes no account and no
membership. A job stored before the option existed has no such field and reads as not asking.

What a line does, by the rules in `TenantImportMembers`:

- Only the seven fields the export writes are read: `userId`, `email`, `displayName`, `roles`, `status`, `joinedAt` and
  `profile`. Any other name on a line is skipped and counted under `membersExtraFields`, so a password hash, a role id or a
  block date in a file reaches nothing. A field of the wrong type, a repeated field, a status that is not exactly `Active`,
  `Suspended` or `Removed`, or a `joinedAt` that is not a time fails the job with the fixed sentence for a bad row, and the
  chunk that held the line commits nothing.
- The account is found by email only, compared as sign in compares it (trimmed, lower case). The `userId` of a line never
  finds an account. A line with no email is skipped and counted under `membersNoEmail`, and an address that is not one
  address (more or fewer than one `@`, a space, a control or hidden character, over 254 characters, the longest the sign up route takes) under
  `membersBadEmail`.
- An account that matches is not changed in any field. It gets a membership of the handle, with the roles the line
  names, and nothing else. A blocked account stays blocked.
- An email with no account creates one: no password (the person signs in by emailed code or a reset), no global roles,
  no groups. The account keeps the `userId` of the line when that id is free and takes a new one when it is not
  (`membersIdChanged`). A handle whose sign up is `Closed` creates no account, and the line is counted under
  `membersClosed`.
- Password hashes, MFA secrets, passkeys, sessions, API keys and invitations are never imported.
- A member whose status is `Removed` is skipped (`membersRemoved`). `Suspended` comes in suspended. A `joinedAt` in the
  future is cut to now.
- Roles are looked up by name. A name that is unknown, that is ambiguous (a handle role and a platform role share it),
  that is `SuperAdmin` or any role that carries a platform capability, or that reaches past the handle, is dropped and
  counted under `membersRolesDropped`, and the member is kept. A role named `Admin` is the platform Admin role and is
  counted under `membersAdmin`: the archive's administrators stay administrators.
- A profile that is not an object of text values, or that breaks the member profile rules (at most 32 attributes, valid
  names and values), is dropped whole and counted under `membersProfileDropped`.
- A line whose email is already a member of the handle (a repeat in the file, or a member the job wrote earlier) is
  skipped and counted under `membersRepeated`.
- An address that ends in `@erased.invalid` is the one an erase leaves on a person's row. It is skipped and counted under
  `membersErasedPerson`, so an import never links to or makes the row of an erased person.
- Each member is written with the audit row `tenant.member.added`, `imported` true, the job id and `invited` true when the
  job made the account and false when it matched one, in the same save as the member. The row holds no email, name or profile value.

At most 100,000 member rows are imported at once. The check refuses a larger archive when `importMembers` is set, the
start answers 409 with that refusal, and nothing is claimed. The number is a constant and not a setting.

The requester is always an administrator of the new handle. When `importMembers` is set and the archive has a row for the
requester, the row keeps its roles and profile, gains `Admin` and is made `Active`, whatever status the archive gave it. When it is not set, the requester's membership
holds `Admin` alone. Both use the same writer as the member routes.

Each chunk commits its accounts, memberships, audit rows and the cursor in one save, so a killed run leaves no second
account. An account or membership made at the same moment by a sign up or another route fails the save with a unique
violation, and the job retries the chunk, which then matches that account.

An erase of the handle removes its memberships and keeps the accounts, as before. The accounts an import created count
under `peopleKept` when the handle was their only one.

`TenantImportMemberTests` covers this.

## Files

A file comes in when this host's file store reports `CanImport` (BarakoCMS.Files does). The check, the start and every run
ask the same question, so a plan lists the `StoredFile` source under `willImport` or under `willSkip` the same way each time. A host
whose file store cannot import lists the source under `willSkip` with the reason "this host's file store cannot import files", the
job writes no record and no bytes for it, and the rest of the archive imports as usual. A job that listed the files and finds the
store unable to import them when it runs stops with the fixed sentence that this host no longer accepts the archive.

What a line does, by the rules in `TenantImportFiles`:

- Only nine fields of the record are read: `Id`, `FileName`, `ContentType`, `IsPublic`, `Alt`, `Caption`, `UploadedBy`,
  `CreatedAt` and `ParentFileId`. The record is never decoded into a stored file. `Provider`, `StorageKey`, `PublicUrl`,
  `Size`, `Width` and `Height` are not read, so a line that names another tenant's key, a path with `../` or a public address of
  another site reads and redirects to nothing. This host picks the storage, the key (`public/` or `private/` by the flag, and a
  name made from the handle and the id, so a second run lands on the same key), the address and the size.
  A field of the wrong type, a repeated field, or a missing or empty `Id` fails the job with the fixed sentence for a bad row.
- The bytes are the entry `files/<id>`, looked up by the id the line parsed to and never by a name from the file. The entry is read
  through a stream that never gives more than one byte past the size the manifest states, and the file store compares the length
  and the SHA-256 with the manifest before it stores anything. A byte that differs fails the job with "The archive changed or is
  damaged." and leaves no record and no object for that file.
- A cached resize (a line with `ParentFileId`) is skipped and counted under `filesVariantsSkipped`. It has no bytes in the archive
  and is made again on demand. A line with no entry is counted under `filesWithoutBytes` (the export names those files under
  `files.missing`), and an entry that no line names under `filesUnreferenced`. Nothing is written for either.
- A file over 10 MB (the upload limit) is skipped and counted under `filesTooLarge`, an empty one under `filesEmpty`, and a file
  the virus scanner finds infected under `filesInfected` (with the `file.refused.infected` audit row an upload leaves). They are
  not refused: the job goes on. A host that stored a file larger than the limit before drops it on import, so check
  `filesTooLarge` after a move.
- A declared type is kept only when it is one an upload accepts and the bytes carry its signature. Any other file is stored as
  `application/octet-stream` and counted under `filesTypeReset`.
- The owner of a file is the `UploadedBy` of the line only when the new handle holds a membership for that account, in any
  status. Any other file belongs to nobody and is counted under `filesOwnerDropped`, so an archive cannot make an account that is
  not a member the owner of a private file. Members are written before files, so with `importMembers` set the members who
  uploaded keep their files. Without it every file arrives owned by nobody, and only someone with `manage_all_files` reads a
  private one.
- A scanner that does not answer is never a pass. The run fails the attempt and the queue tries it again from the last chunk it
  committed, so the job does not fail for it until the queue gives up. A file store that throws for any other reason is a retry too.
- A store that says it imports and then refuses the call (`NotSupportedException`) does not fail the job: the file is skipped and
  counted under `filesCannotImport`.
- An id that already exists in the handle and is not this import's stops the job with the sentence for a repeated id. A second
  line for one id inside one chunk stops it the same way, after the file of the first line is stored (the store commits each file on its own
  session), and the erase of the suspended handle removes it. A second line for an id that an earlier chunk wrote is not a stop: the file
  store answers that it is already stored, the first line wins, and `filesUnreferenced` counts one entry too few for each repeat.

The file store commits each file on a session of its own: the record first, then the bytes. A chunk of files ends at
`BatchSize` lines, when the entries it has opened add up to `Tenants:Export:PartMaxBytes`, or when the run's slice is out of time
(checked after each file), whichever is first, so a chunk is a few files of 10 MB or hundreds of small ones. The chunk's commit holds the job and its cursor. A run killed between a file's bytes and
the cursor finds the record again, and the store answers that it was already stored, writes the bytes again under the same key and
makes no second record or object.

What a failed import leaves, and the erase: a file that stopped before its record was saved leaves nothing. A record whose bytes
were not put (the put failed or the run died) leaves a record and no bytes. A failed or cancelled job leaves the records and
objects written so far, and the handle stays suspended. The erase of the handle, which the start already requires this host to be able
to do, removes the objects first (an object that is already gone is not an error) and then the record of each file, so no record and no
object of the import is left. Bytes are never written without a committed record that names them, which is what lets the erase
find every one.

`TenantImportFileTests` covers this.

## Still to do under #897

Checking an archive, the routes, the writing of the documents of an archive, members and the bytes of files are done. Still to
do: move, a transfer key for connector secrets, a chunked import for tenants over the entry limit, tenant-admin
self-service, and event history in the archive.
