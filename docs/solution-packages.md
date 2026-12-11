# Solution packages

A solution package is one JSON file that sets up a tenant for a kind of site: a config document plus a
`package` header that says what it is. `POST /api/config/packages/install` applies it through the
config engine, and the tenant keeps one record saying which package and version it runs.

It is the config document from [delivering-a-client-project.md](delivering-a-client-project.md#4-model-the-content-inside-the-tenant)
with a header. Everything `POST /api/config/apply` does, install does, in the same transaction, with
the same checks per section. A package adds a name, a version, what it needs, and a plan you have to
read before it runs.

A content type [blueprint](blueprints.md) is smaller: it creates content types and nothing else, and
keeps no record. Use a blueprint to start a schema. Use a solution package to hand over a tenant with
content types, roles, rules, workflows and connectors together.

## The file

```json
{
  "version": 1,
  "package": {
    "name": "blog-starter",
    "version": "1.2.0",
    "title": "Blog starter",
    "description": "Posts, authors and an editor role.",
    "requires": {
      "core": ">=6.0.0 <7.0.0",
      "modules": { "Files": ">=6.0.0", "Import": "" }
    }
  },
  "contentTypes": { },
  "roles": { }
}
```

The sections after the header are the ones `GET /api/config/export` writes, so a model built by
clicking becomes a package by adding a header to its export.

| Header key | Rule |
| --- | --- |
| `name` | Required. 2 to 64 characters: lowercase letters, digits and dashes, from a letter, not ending in a dash. |
| `version` | Required. Semantic version 2.0 (`1.2.0`, `1.2.0-rc.1`), without build metadata, at most 64 characters. |
| `title` | Optional text, at most 120 characters, no control characters. |
| `description` | Optional text, at most 1000 characters, no control characters. |
| `requires.core` | Optional version range the server's core version has to satisfy. |
| `requires.modules` | Optional object from a module name to a version range, at most 50 modules. An empty string means any version. |

A range is up to 8 comparators separated by spaces, each one of `>=`, `<=`, `>`, `<` or `=` (or none)
and a version: `>=6.0.0 <7.0.0`. A module has to be installed and enabled. A module that reports no
version satisfies only an empty range. Versions compare by semver precedence, so `6.0.0-rc.1` does
not satisfy `>=6.0.0`, and `7.0.0-rc.1` does satisfy `<7.0.0`. To keep the prereleases of the next
major out, end the range at its lowest prerelease: `>=6.0.0 <7.0.0-0`.

The header holds those keys and nothing that runs. A key it does not know, such as `scripts` or
`postInstall`, is refused by name. Nothing in a package is fetched by URL, and the server never reaches
out for one.

A package does not carry data. A section that is data and not configuration (`contents`) is refused,
and so is a plain `plan` or `apply` of a document that has a `package` key: `package` is reserved, and
the error points to the install route. A package may not change a platform role or its permission
rules. Those are shared by every tenant, so a role or rule that names one is refused whoever the
caller is. Secret values stay out of a document, as they do for apply.

A package is at most 2 MiB as compact JSON.

## Routes

All of them need the `manage_config` capability, and a section is checked against the capability its
own routes ask for, as for `apply`. They are in the Config group of the OpenAPI document.

| Route | What it does |
| --- | --- |
| `POST /api/config/packages/plan` | Reads the file, checks it, and answers the plan, the file's hash and the state. For another version of the package the tenant runs, it also answers an `upgrade` block ([below](#planning-an-upgrade)). Writes nothing. |
| `POST /api/config/packages/install` | Applies the file and records the package. |
| `GET /api/config/packages` | The package the tenant runs, or `{ "installed": null }`. `hasBaseline` says whether the installed file is kept. |
| `DELETE /api/config/packages` | Forgets the record and the file kept with it. The configuration the package applied stays. Answers 204 even when there was nothing to forget. |

Plan and install take `{ "document": { ... } }`. Plan also takes an optional `from`, the file of the version the tenant runs, for [planning an upgrade](#planning-an-upgrade) when the record keeps no file. Install also takes `expectHash`, which is required:
the 64 hex characters of the hash the plan returned. A missing or malformed one is a 400. One that does
not match the file is a 409, and nothing is applied, so the plan you read is the file that runs.
`allowDestructive` is not accepted. A plan that would remove something answers 409 with the plan, and
nothing is applied.

The hash is the SHA-256 of the file as canonical JSON: object keys sorted, no spaces, numbers and
string escapes as JavaScript writes them. The `barako` command line computes the same hash, and
`PackageHashTests` pins the digests of fixed documents.

The answer is the plan the config routes give, with the package beside it:

```json
{
  "package": { "name": "blog-starter", "version": "1.2.0", "hash": "9f2c...", "state": "none" },
  "plan": { "applied": true, "sections": [ ] }
}
```

`state` is what the tenant held before the call:

| State | Meaning | Install answers |
| --- | --- | --- |
| `none` | The tenant has no record. | Applies and records. |
| `same` | The same package, version and hash. | 200, nothing applied, nothing written. |
| `other-version` | The same package, another version. | 409. Upgrading is not supported yet. A plan answers the `upgrade` block. |
| `other-content` | The same version with another hash. | 409. |
| `other-package` | Another package. | 409. A tenant runs one. |

## What a file that leaves something out does

A section the file does not have is not touched. For a section it does have, the plan follows the rule
of that section, which is the one `apply` follows. Install never takes `allowDestructive`, so a plan
with a destructive change answers 409 and nothing is applied.

| Section | The file leaves out | Destructive in a plan |
| --- | --- | --- |
| `contentTypes` | A type the tenant has is kept. | A type that loses a field, or changes a field's type or reference. |
| `numbering` | A type's rule is kept. | Nothing. |
| `roles` | A role the tenant has is kept. | A role that loses a capability. |
| `permissionRules` | A rule a role holds on one of the tenant's own content types is removed, whichever role holds it. A rule on a type of another tenant is left alone. | The removal of such a rule. |
| `workflows` | A workflow the tenant has is deleted (a module's own workflow is not). | The deletion, and a change that drops a stored credential. |
| `connectors` | A connector the tenant has is deleted. | The deletion, and a change that clears its secrets. |
| `siteSettings` | The entry is never removed. | A field the file clears. |
| `tests` | A test case the tenant has is deleted. | The deletion. |

So a package converges a tenant to "exactly these" for workflows, connectors, test cases and permission rules.
For content types, numbering rules and roles it only adds and changes.
A request is not part of a package, so a test case may name one the tenant does not have. It installs, and the plan notes the request.

Install is all or nothing. The configuration, the record and the audit entry commit together, and a
failure in any section, a requirement that is not met or a write that races another install leaves
none of them. A race answers 409 and says to plan again. An install whose plan is empty, because the
tenant already matches, still records the package.

Install writes `package.installed` to the audit log, with the name, version and hash. Removing the
record writes `package.removed`, unless there was none. An install that is refused, whether by the
engine or before it (a wrong `expectHash`, another package, an unmet requirement, a bad header), writes
`config.refused`, the entry a refused apply writes: the status and counts, and no value from the file.
A plan writes nothing.

## What is recorded

One record per tenant: the name, version, title, hash, what the header required, the core version at
install, the sections the file held, when, and by whom. It is a label, not a lock. Editing the
configuration afterwards does not change it. A plan of another version [does detect the edit](#planning-an-upgrade),
by comparing what the tenant holds with the file that was installed. A tenant erase deletes the record with the rest
of the tenant.

## The installed file

Install also keeps the file it installed, in the same transaction as the record, so one install
writes both or neither. It is the canonical JSON the hash was taken over, header included, so the text
and the recorded hash can be checked against each other. It is at most 2 MiB, the size limit of a
package, and there is one per tenant. No package route returns it, and it is in no log or audit entry.
A tenant export archive carries it as stored, and only a platform administrator can start and
download one.

A record can exist without a file: it was installed before the file was kept, or a delete raced an
install.

- `hasBaseline` on `GET /api/config/packages` is `true` when a file is kept and its SHA-256 is the
  record's hash. It is `false` for a record with no file and for a record whose stored file has another
  hash. Such a tenant plans and installs exactly as before, and the same file again does not add a
  file. Remove the record and install again to get one.
- A refused or failed install keeps nothing, and the same file again writes nothing.
- `DELETE /api/config/packages` removes the file with the record.
- A tenant erase removes it. A tenant export archive carries it under
  `data/barakoCMS.Features.Config.Packages.TenantPackageFile/`, written as stored, since a package holds
  no secret value.
- Each tenant has its own. One tenant cannot read, replace or delete another's.

An existing database needs `migrations/6.0.0/tenant-packages.sql` and
`migrations/6.0.0/tenant-package-files.sql`. The rollbacks (`rollback-tenant-packages.sql` and
`rollback-tenant-package-files.sql`) keep the tables, since nothing a host reads is lost: the
configuration stays and only the label and the kept file go.

## Planning an upgrade

Install of another version of the package is still refused with 409, and its message is unchanged:
upgrading is not supported yet. That stays so until the install side of upgrades ships. What exists now
is the plan, so a reviewer can see what an upgrade would do.

`POST /api/config/packages/plan` with a file whose name is the installed package and whose version is
another one (state `other-version`) answers `package`, `plan` and an `upgrade` block. For this state
`plan` is not the plain diff of the file against what is stored: it is the plan of the effective document
described below. Nothing is written: every engine run is rolled back, no document is stored and no audit
entry is added.

The upgrade is worked out from three things: the file the tenant installed (A), the file in the request
(B) and what the tenant holds now. A plan of A against the tenant says which of A's documents the tenant
changed or removed since install. B is compared with A, key by key. The engine is then asked to plan an
effective document: B where B differs from A and the tenant did not touch the document, and the tenant's
own document everywhere else, so the plan does not undo an edit or delete something the package never
had. `plan` is the engine's plan of that document. Where B changes a document the tenant also changed,
the plan keeps the tenant's version and the item says a resolution is needed. The plan never picks for
you. The item says what choosing the new file's version would do to the tenant's document, in the
engine's own words for that change (a destructive one names what it would remove), and in one line that
the tenant changed it since install. Where the new file could not be planned for the section, the item
says that what replacing it would do could not be read. An item for a key B drops and the tenant changed
says that removing it deletes the tenant's document.

The plan of A and the plan of B each hand back the tenant's own documents in the sections that delete what
their file leaves out (workflows, connectors, permission rules, test cases), so they change only keys the
file names. A workflow of the tenant's with a run in flight, or a rule the tenant holds on a shared role,
neither blocks the comparison nor is refused to a caller without the platform capability.

A file may spell a key in another form than the engine stores it in: `BlogPost` is stored as `blogpost`,
and a rule key `Editor/BlogPost` is stored with the type half normalised. Keys are matched the way each
section matches them (content type names and the type half of a rule key as `ContentTypeName.Normalize`
does, numbering keys without case, every other key exactly), and an item keeps the key the file uses.
When A and B spell one document two ways (`BlogPost` in A and `blogpost` in B, for a content type), it is
one item under B's spelling. In a section that matches keys exactly, `Digest` and `digest` are two
documents and two items.

```json
{
  "package": { "name": "blog-starter", "version": "1.1.0", "hash": "...", "state": "other-version" },
  "plan": { "applied": false, "sections": [ ] },
  "upgrade": {
    "fromVersion": "1.0.0",
    "fromHash": "...",
    "toVersion": "1.1.0",
    "direction": "upgrade",
    "baseline": "recorded",
    "token": "...",
    "items": [
      { "section": "contentTypes", "key": "post", "change": "changed", "changedSinceInstall": true,
        "outcome": "needs-resolution", "needsResolution": true,
        "summary": "The package changes 'post', and it was changed here since install. Keep it or replace it. Replacing it would change content type 'post'.",
        "details": ["field 'notes' is removed, with the values entries hold in it", "Changed here since 1.0.0: this tenant's copy no longer matches what 1.0.0 installed."] }
    ],
    "kept": { "workflows": 3, "connectors": 0 },
    "notes": [ "The title is 'Blog starter' in 1.0.0 and 'Blog' in 1.1.0. Check this is the same package." ]
  }
}
```

| Field | Meaning |
| --- | --- |
| `fromVersion`, `fromHash` | The version and hash of the tenant's record. |
| `toVersion` | The version of the file in the request. |
| `direction` | `upgrade` or `downgrade`, by semver order of the two versions. A downgrade is planned in full, so a reviewer sees what it would change. |
| `baseline` | Where A came from: `recorded` (the file kept at install), `supplied` (the `from` field), or `missing`. |
| `token` | SHA-256 over the changes of the plan (section, key, kind, summary, details, and the section's errors, not its notes), the items, and both hashes. It is the same for two plans of an unchanged tenant and file, and it changes when any of those does. Absent when the baseline is missing. |
| `items` | Only the keys that change something or need a decision, never more than the two files name. A key the file changes in text and the tenant already holds as the file says, in the engine's terms, is not an item. |
| `kept` | Per section the file carries, how many documents the tenant holds that no item lists: its own, and ones the package does not change. |
| `notes` | What is worth knowing and is not an item: a title or description that differs, a section the new file leaves out (it is not touched), a section that could not be compared, and a change the plan holds for a document neither file names. |

Each item says how B differs from A for the key (`change`: `added`, `changed` or `removed`), whether the
tenant's document is no longer what A made (`changedSinceInstall`, true for a document the tenant edited
or removed, and for one B adds that the tenant already holds), and what happens (`outcome`):

| Outcome | When |
| --- | --- |
| `created` | B adds the key and the tenant does not hold it. |
| `changed` | B changes the key and the tenant did not touch it. |
| `removed` | B drops the key, the tenant did not touch it, and the section deletes what its file leaves out (workflows, connectors, permission rules, test cases). The plan holds the removal as a destructive change. |
| `orphaned` | B drops the key from a section that never removes anything (content types, roles, numbering rules, site settings). It stays. |
| `needs-resolution` | The tenant changed a document B also changes, B drops one the tenant changed, or B adds one the tenant already holds with other content. The plan keeps the tenant's version. |

A key B leaves as A had it is not listed. A key the tenant removed that B drops is not listed either.
If the tenant holds a document as B adds it, nothing is listed.

### The installed file

- `recorded`: the record keeps the file it installed, and its text hashes to the record's hash.
- `supplied`: the record keeps no file (it was installed before files were kept, or a stored file is not
  the record's), and the request carries it in `from`. `from` counts against the 2 MiB package limit, is
  read by the code that reads `document`, and its hash has to be the hash the record holds, or the
  answer is 400. A tenant cannot supply another tenant's file for this reason.
- `missing`: neither. The answer is 200 with the plain diff of the file against what is stored, as before,
  `baseline: "missing"`, no items, and no token. Supply the file of the installed version in `from`.

`from` is refused with 400 when the record keeps its file (leave it out), and when the state is not
`other-version`. A section the installed file names and this server does not know any more (its module is
off) is left out of the comparison, and a note says so.

### What a caller needs

The plan reads each section A or B names, so the caller needs the read capability of each, or the answer
is 403 and says which. A plan of another version could answer only 200 before, so these are new answers
for this state (a `from` that is refused is a 400 too), and no other state answers differently. The file
in the request is held to what an install holds it to: an unmet `requires` or a role or rule that names a
platform role is 400. That check is on the keys of the file in
the request, and not on the tenant's own documents the plan hands back to the engine. A rule the tenant
holds on a platform role is kept and does not stop the plan.

### What a plan cannot tell

- A reviewer who sees `needs-resolution` decides outside the plan today: nothing can resolve it until the
  install side ships. The token covers the plan with every undecided item kept. Choosing the new file's
  version stages a different plan, and the install slice has to bind consent to what that adds, a
  destructive change included.
- The plan reads the tenant in four steps, each its own snapshot: the tenant's documents, a plan of A, a
  plan of B, and the plan of the effective document. A write between two of them gives a plan that mixes
  states, and nothing in the plan binds them. The install side of upgrades is not built yet, and it has to
  plan again inside its own transaction before it applies anything.
- A plan that cannot be read for a section (an error, a conflict or a refusal, or a section the engine did
  not reach because a write took a name while it staged) is never read as "no change". A note names the
  section and the file whose plan could not be read. Where it is the plan of A, every document of that
  section counts as changed here, which asks for a decision and overwrites nothing. Where it is the plan of
  B, nothing counts as changed here because of it, but the check that the tenant already holds the new
  document is off for that section, so a document the tenant already holds can still appear as an item, and
  an item there that needs a decision says that what replacing it would do could not be read.
- A plan of another version runs the engine three times (a plan of A, a plan of B and the plan of the
  effective document), each rolled back, after one read of the tenant's documents, so it costs about three
  plain plans. Each run that holds a change empties the permission cache, as a plain plan with a change
  does, so one upgrade plan can do that three times.
- The tenant's own documents are handed back to the engine, and the engine checks them again by today's
  rules. A workflow whose action label holds a character the 6.0 rules refuse (see
  `docs/upgrading-to-6.0.md`), or one the caller has no right to create, is a section error naming it, and
  every workflow change in that section then needs a decision. Other sections are not blocked. A plain plan
  of the new file alone does not do this.
- Two workflows stored under one name cannot be exported, so the plan answers a section error naming the
  name, and every workflow change needs a decision until one is renamed or deleted.
- A section holds at most 5000 documents (`ConfigDocument.MaxDocumentsPerSection`). A tenant that holds more
  than that in a section the new file names (permission rules, one for each role and type, are the likeliest)
  gets a 400 that names the count, as a plain export brought back does.
- The plan cannot say who changed a document, or when.

## Not in this version

Installing an upgrade (resolutions, consent to destructive changes, the token taken back by install),
steps that write data, a directory of packages, licensing and a YAML form on the server. The command
line reads YAML and sends JSON.
