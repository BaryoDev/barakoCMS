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
| `dataSteps` | Optional array of [data steps](#data-steps), at most 50. |

A range is up to 8 comparators separated by spaces, each one of `>=`, `<=`, `>`, `<` or `=` (or none)
and a version: `>=6.0.0 <7.0.0`. A module has to be installed and enabled. A module that reports no
version satisfies only an empty range. Versions compare by semver precedence, so `6.0.0-rc.1` does
not satisfy `>=6.0.0`, and `7.0.0-rc.1` does satisfy `<7.0.0`. To keep the prereleases of the next
major out, end the range at its lowest prerelease: `>=6.0.0 <7.0.0-0`.

The header holds those keys and nothing that runs. A key it does not know, such as `scripts` or
`postInstall`, is refused by name. Nothing in a package is fetched by URL, and the server never reaches
out for one. `dataSteps` is data, a closed list of kinds with fixed keys, and nothing in it is evaluated.

A package carries no entries. A section that is data and not configuration (`contents`) is refused,
and so is a plain `plan` or `apply` of a document that has a `package` key: `package` is reserved, and
the error points to the install route. A [data step](#data-steps) only moves or defaults values of
entries the tenant already has. A package may not change a platform role or its permission
rules. Those are shared by every tenant, so a role or rule that names one is refused whoever the
caller is. Secret values stay out of a document, as they do for apply.

A package is at most 2 MiB as compact JSON.

## Data steps

A new version of a package may need the entries a tenant already holds to change with its types: a field
renamed, a value filled in where there is none. The header declares that as `dataSteps`, an array of at most
50 steps, each an object with an `id`, a `kind` and the keys of its kind, and no other key. An unknown key or
kind is refused by name.

```json
"dataSteps": [
  { "id": "rename-summary", "kind": "renameField", "type": "post", "from": "Excerpt", "to": "Summary" },
  { "id": "default-status", "kind": "setDefault", "type": "post", "field": "Status", "value": "draft" },
  { "id": "split-author", "kind": "splitField", "type": "post", "field": "Author", "into": ["FirstName", "LastName"], "separator": " " },
  { "id": "views-number", "kind": "convert", "type": "post", "field": "Views", "map": { "many": "1000" } }
]
```

| Kind | Keys | What it would do |
| --- | --- | --- |
| `renameField` | `type`, `from`, `to` | Moves the value held under `from` to `to` and drops `from`, as the field rename route does. A value already under `to` is kept, and the old one is dropped. |
| `setDefault` | `type`, `field`, `value` | Sets `value` on the entries that hold no value, or null, under `field`. An empty string is a value. |
| `splitField` | `type`, `field`, `into`, `separator` | Cuts the text under `field` at the first `separator`, writes the part before it to the first name of `into` and the rest to the second, and drops `field`. See [splitField](#splitfield). |
| `convert` | `type`, `field`, `map` | Reads the value under `field` as text, looks it up in `map`, and writes it as a value of the type the file gives `field`. See [convert](#convert). |
| `Module.kind` | `type`, `fields`, `with` | A kind a module on the server adds, such as `Shop.normalizePhone`. See [A module's kind](#a-modules-kind). |

`id` is lowercase letters, digits and dashes, 2 to 64 characters, and unique in the file. A type is matched
as `ContentTypeName.Normalize` matches it, and a field name ignoring case, as an entry's keys are.

A plan and an install check the steps against the file's own `contentTypes` section, and refuse the file with
a 400 that names the step by id:

- `type` is a content type of the file. For `renameField`, `to` is a field of it and `from` is not (a copy is
  not a rename), and the two names differ ignoring case.
- For `setDefault`, `field` is a field of the type and `value` is one string, number or boolean that the
  field's type accepts, at most 1000 characters. A choice value is one of its options. A list, an object
  or null is refused, and so is a default for a field that holds a list.
- Neither field is a token, a computed field or a rollup, and neither is named by a uniqueness rule, a
  transition, the numbering rule, a lookup, the lines of another type, a formula or a rollup over the type.
  The field change route refuses a field a header line or a rollup names. For a rule it is stricter: the
  route carries a rule along to a renamed field, and a step does not yet, so a file in which a rule names
  the new field is refused for now.
- A rename's `to` is Public in the file. For a step the plan lists, its `from` is Public in the installed file
  when that file declares it, and has the same type, list-ness and currency as `to`, since a rename keeps
  the values as they are and converting is a later step. Values would sit under a name the type does not
  declare, where reads do not mask them, so only a Public field is renamed.
- A number default has at most 15 digits, since the hash of a file writes every number as a double and two
  longer numbers could share one. Write a longer one as text.
- A definition that holds a null where a list or a field belongs is an error naming the step, as is a field
  of a step that has no type.

A first install checks every step, and so does a plan that has no installed file to compare with or is a downgrade. An upgrade checks the steps it lists, and not the ones the installed file
holds: those ran, and a later step may have renamed the field they name. The same file again is `same` and
is not checked. The steps are also checked against the content types the tenant holds that the file does
not declare, for a rollup or lines that read the field, and only for a caller who may read content types.

An error never holds a `value` or a stored entry value. A step is named by id, type and field only.

### splitField

`into` is a list of two field names, `separator` is a literal text of 1 to 20 characters, and nothing is read as a
pattern: `.` is a dot, `\s+` is those three characters, and a space or a line break is a separator like any other.
The names `field` and the two of `into` are three different fields, ignoring case.

| Entry holds under `field` | Result |
| --- | --- |
| `Ada Lovelace` | `Ada` in the first field, `Lovelace` in the second. |
| `Ada King Lovelace` | The cut is at the first separator only: `Ada`, and `King Lovelace` with its separator kept. |
| `Madonna`, no separator | The whole text goes to the first field and the second is not written. |
| ` Lovelace` or `Ada `, an empty side | An empty side is not written. The other is. |
| A text that is only the separator | Neither is written and `field` is dropped. |
| A target that already holds a value | It keeps the value, the other side is still written, and the old text is dropped. |
| No value, null, an empty text, or anything that is not a text | The entry is left as it is. |

A plan and an install refuse the file when `field` is still a field of the type in the file (a split moves, it
does not copy, so take it out of the type), when a name of `into` is not a field of the type, or when a name of
`into` is not a Public single value `string` or `text` field. The same limits as for a rename apply to all three
names: none is a token, a computed field or a rollup, and none is named by a rule, a header or a rollup. In the
plan, `entries` counts the entries that hold a non-empty text under `field`, and `skipped` counts those of them
where a target already holds a value. In an upgrade, if the installed file holds `field`, it must hold it as Public text, and so must the type as the tenant holds it now.

### convert

`map` is an object of at most 100 pairs, each side text of 1 to 200 characters, matched exactly and with case.
It may be empty, which reads each value as it is. No value of the map is also a key, so running the step again
maps nothing twice. The step reads each stored value as text, looks it up in `map`, and keeps the result when it is
a value of the type the file gives `field`: a number for `int` or `decimal`, `true` or `false` for `bool`, one of the
options for a `choice`, and so on for the types of the field change route (`string`, `text`, `markdown`, `int`,
`decimal`, `bool`, `date`, `datetime`, `email`, `url`, `slug`, `choice`). The same conversion the field change route
runs does the reading.

A convert never drops a value. When an entry holds a value that does not become a value of the new type, the plan
counts it in `skipped` and notes the step, and an install of that plan is refused with a 409 that names the step and no
value. Add the value to `map` or correct the entries, then plan again. An entry whose value is already what the
convert would write, an entry with no value and an entry with a null are not written. The type change itself (the
field is `string` in the installed file and `int` in the new one) is the file's own change, and the install needs
`allowDestructive` for it as for any retype. The file is refused when `field` is not a field of the type, is not Public (the plan answers counts of what the step
finds, which a reader who may not read a Hidden or sensitive value must not get, so the type in the file, the installed file
and the type as the tenant holds it now must all say Public), holds a
list, a token, a computed value or a rollup, is named by a rule, a header or a rollup, is not one of the types above,
or has a map value that is not a value of its type. An upgrade also refuses a `field` that the installed file holds
as a list or as a type a convert does not read.

### A module's kind

A module on the server can add kinds of data step under its own name (see "Data step kinds" in `MODULES.md`). A step
of one is `{ "id", "kind": "Module.kind", "type", "fields", "with" }`: `fields` is 1 to 10 names of single value
Public fields of the type, and `with` is an optional object of at most 4000 characters once written as compact JSON, however the file spaces it, for the kind's own
values. Nothing else is a key. A file that names a kind no module on the server adds is refused with a 400 that
names the step and the kind. The module checks the step when the file is planned, and its sentences come back with
the step id, cleaned of credentials and at most 5 of them, each cut to 300 characters.

The kind answers, for each entry, the values to write to the fields the step names, and nothing else. Core writes
a value only for those fields, only a string, a number or a boolean the field's type accepts, in 1000 characters at
most, through the same event a rename writes, in the upgrade's transaction. Any other answer fails the upgrade.
When the module's code throws, the upgrade fails with a sentence core wrote, "the module's code ended with an error,
and its text is not shown", and nothing is applied. The exception's text is not in the answer, the audit entry or
the log, and the log names the exception type only.

### Order, and what is counted

A plan counts every step against the entries as they are before any step runs. A split, a convert or a step of
a module's kind that names a field an earlier step of the same type names would find other entries than it
counted, so the file is refused with both ids. Give the two steps to two versions of the package. A rename or a default
may follow a convert or a module's step that names its field, since it can only find fewer entries than counted, but
not a split of it, which moves the values away, so the file is refused with both ids.

A convert and a module's step are counted by running what they do over the entries of the type, which is bounded.
The steps of one upgrade read at most 5000 entries between them and 30 seconds, counted and run on one clock that starts before the count at the install, and the same limits hold there.
A step that would read more is listed with the reason, and an install of that plan is refused.

### What a plan lists

The plan of another version lists, in `upgrade.dataSteps`, the steps the new file holds whose `id` the
installed file does not hold, in file order. A tenant that skips a version still gets every step, and a
step both files hold is not listed. The list is there whenever the new file declares steps, and empty when
all of them are held. A downgrade lists none.

| Field | Meaning |
| --- | --- |
| `id`, `kind`, `type` | The step. |
| `from`, `to`, `field` or `fields` | The field names of its kind. `fields` is the two a split writes, or the ones a module's step may write. |
| `entries` | How many of this tenant's entries the step would change. A rename counts entries that hold a value under `from`, a default counts entries with no value or a null under `field`, a split counts entries that hold a non-empty text, and a convert and a module's step count the entries they would write. |
| `skipped` | For a rename, how many of those entries already hold a value under `to`, so that value stays and the old one is dropped. For a split, how many already hold a value in one of the two fields. For a convert, how many hold a value that does not convert, which refuses an install. Always 0 for a default and for a module's step. |
| `total` | How many entries the type holds. |
| `summary` | The step in words. A type with no entries is listed with `entries: 0` and says so. |

The `token` covers the listed steps and their counts, so a plan asked for later, when the tenant holds more
entries, has another token. A plan of a file without steps answers what it always did. A step does not lift
the need for `allowDestructive`: a field the new file drops stays a destructive change, and the plan
lists the step beside it.

Every plan and install answer carries `package.dataSteps`, the number of steps the file declares. It is left
out when the file declares none. The counts are of the caller's tenant, and a plan reads them and writes
nothing. The caller needs the same capabilities as for any plan of the file's sections.

### What runs

An `install` with `upgrade` runs the steps the plan lists, after the configuration is staged and in the
same transaction. The configuration, the entries, the record, the kept file and the `package.upgraded` audit
entry commit together, or none of them does. The audit entry gains two counts when steps ran, `dataSteps` and
`entriesChanged`, and never a value.

- A step reads only the entries that still need it, so running it again over what it wrote changes nothing.
  The same install sent again is `same` and writes nothing.
- The install takes the exclusive type lock of every type a step names, as a field change does, whether or not
  the file changes that type, together with the locks of the `contentTypes` section in one order (lowest
  name first). It counts again inside the transaction, under those locks. Counts that are not the plan's
  answer 409 and say to plan again, and nothing is applied. An entry added after the plan does this. The lock is
  held for the whole upgrade, up to the 30 second cap on the steps and the time the configuration apply takes, so
  a write to an entry of the type that takes the shared type lock (create, `PUT`, rollback, batch, a rollup
  drain) waits for the commit and then applies to the rewritten entry.
- A step is checked again, in the transaction, against the content type as the tenant holds it then, with the
  checks the plan makes against the file. For a type the upgrade writes from the file the two are one. For a
  type it leaves as it is (the same in both files, or one the tenant edited and kept) the tenant's definition
  counts: a field the step moves from that the type still declares, a field it moves to or sets that the type
  does not declare, or holds as a token, a computed field or a rollup, answers 409 with the step's id and
  applies nothing. The plan says so in its notes.
- A rename keeps a value already under the new name and drops the old one. A default is set where an entry
  holds no value or a null, and not on an empty string.
- Entries are rewritten with `ContentFieldChanged` events, the event a field rename writes, in the
  installing tenant only. The history, realtime, CDN purge and rollup paths react as they do for a rename,
  and they run after the upgrade commits. A workflow does not start, since nobody edited the entry, but a
  `Wait` on a field of the entry may resume when a step changes that field. A rename is also recorded as a
  completed field rename, so the history of a field raised above Public masks the old name as it does after
  a rename by the field route. A rename writes the field name as the type declares it.
- Steps run in file order, and a later step sees what an earlier one wrote. A step that names a field an
  earlier step of the same type renamed to or set is counted by the plan before that step runs, so it may
  rewrite fewer entries than the plan counted, never more. The cap counts the plan's numbers.
- One upgrade rewrites at most 5000 entries across its steps and its steps run for at most 30 seconds. A
  plan that would pass the first says so in its notes, and an install of it answers 409 with the count.
  Nothing is applied in either case.
- A field change running on a step's type answers 409 and applies nothing.

A step does not lift `allowDestructive`. A file whose steps the checks refuse is refused with a 400 on
install as on plan, before anything is staged. A first install of a file with steps applies the
configuration only, and runs none: the plan says how many the file declares.

## Routes

All of them need the `manage_config` capability, and a section is checked against the capability its
own routes ask for, as for `apply`. They are in the Config group of the OpenAPI document.

| Route | What it does |
| --- | --- |
| `POST /api/config/packages/plan` | Reads the file, checks it, and answers the plan, the file's hash and the state. For another version of the package the tenant runs, it also answers an `upgrade` block ([below](#planning-an-upgrade)). Writes nothing. |
| `POST /api/config/packages/install` | Applies the file and records the package. With `upgrade`, it upgrades the package the tenant runs to another version ([below](#installing-an-upgrade)). |
| `GET /api/config/packages` | The package the tenant runs, or `{ "installed": null }`. `hasBaseline` says whether the installed file is kept. |
| `DELETE /api/config/packages` | Forgets the record and the file kept with it. The configuration the package applied stays. Answers 204 even when there was nothing to forget. |

Plan and install take `{ "document": { ... } }`. Plan also takes an optional `from`, the file of the version the tenant runs, and an optional `resolutions`, both for [planning an upgrade](#planning-an-upgrade). Install also takes `expectHash`, which is required:
the 64 hex characters of the hash the plan returned. A missing or malformed one is a 400. One that does
not match the file is a 409, and nothing is applied, so the plan you read is the file that runs.
`allowDestructive` is not accepted at the top level. A plan that would remove something answers 409 with the plan, and
nothing is applied. An upgrade has its own `allowDestructive`, inside `upgrade`.

Install also takes an optional `requireTests`. A package file may carry a `tests` section, and with `requireTests` true, or
left out while `Config:Tests:RequireOnApply` is on, the cases run first and an install whose cases fail answers 409 with the
cases in `plan.tests` and writes nothing. See [Requiring the cases on apply](config-tests.md#requiring-the-cases-on-apply).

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
| `other-version` | The same package, another version. | 409 without `upgrade`. With `upgrade`, an [upgrade](#installing-an-upgrade). A plan answers the `upgrade` block. |
| `other-content` | The same version with another hash. | 409. |
| `other-package` | Another package. | 409. A tenant runs one. |

## What a file that leaves something out does

A section the file does not have is not touched. For a section it does have, the plan follows the rule
of that section, which is the one `apply` follows. A first install never takes `allowDestructive`, so a plan
with a destructive change answers 409 and nothing is applied.

| Section | The file leaves out | Destructive in a plan |
| --- | --- | --- |
| `contentTypes` | A type the tenant has is kept. | A type that loses a field, or changes a field's type or reference. |
| `numbering` | A type's rule is kept. | Nothing. |
| `roles` | A role the tenant has is kept. | A role that loses a capability. |
| `permissionRules` | A rule a role holds on one of the tenant's own content types is removed, whichever role holds it. A rule on a type of another tenant is left alone. | The removal of such a rule. |
| `workflows` | A workflow the tenant has is deleted (a module's own workflow is not). | The deletion, and a change that drops a stored credential. |
| `connectors` | A connector the tenant has is deleted. | The deletion, and a change that clears its secrets. |
| `queries` | A saved query the tenant has is marked deleted, and can be restored. | The deletion. |
| `screens` | A screen the tenant has is deleted. | The deletion. |
| `siteSettings` | The entry is never removed. | A field the file clears. |
| `tests` | A test case the tenant has is deleted. | The deletion. |

So a package converges a tenant to "exactly these" for workflows, connectors, queries, screens, test cases and permission rules.
For content types, numbering rules and roles it only adds and changes.
A screen names its roles by name, so a package may name a platform role without carrying it. A dashboard names saved queries, and a package carries them in its `queries` section, which runs before `screens`, so one file installs a dashboard with its queries. A stored screen that has gone stale
blocks a package that carries it back, a screen whose roles are all deleted is not in an export, so a package made from that export plans its deletion and an upgrade notes it as a change neither file names (consent needed), and a server older than the `screens` section refuses a package that has one, naming the section.
A request is not part of a package, so a test case may name one the tenant does not have. It installs, and the plan notes the request.

Install is all or nothing. The configuration, the record and the audit entry commit together, and a
failure in any section, a requirement that is not met or a write that races another install leaves
none of them. A race answers 409 and says to plan again. An install whose plan is empty, because the
tenant already matches, still records the package.

Install writes `package.installed` to the audit log, with the name, version and hash. An upgrade writes `package.upgraded`. Removing the
record writes `package.removed`, unless there was none. An install that is refused, whether by the
engine or before it (a wrong `expectHash`, another package, an unmet requirement, a bad header), writes
`config.refused`, the entry a refused apply writes: the status and counts, and no value from the file.
A plan writes nothing.

## What is recorded

One record per tenant: the name, version, title, hash, what the header required, the core version at
install, the sections the file held, when, and by whom. An upgrade updates the record and keeps who
installed it and when. It sets the version, title, hash, requirements, core version and sections to the
new file's, and adds `previousVersion`, `upgradedAt` and `upgradedBy`. It is a label, not a lock. Editing the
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

Install of another version of the package without `upgrade` is refused with 409, as it always was.
The plan shows a reviewer what an upgrade would do, and [installing an upgrade](#installing-an-upgrade)
applies it.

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
| `dataSteps` | The [data steps](#what-a-plan-lists) the new file holds and the installed one does not, with how many entries each would change. Left out when the new file declares none. |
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

- Without `resolutions`, the token covers the plan with every undecided item kept. Choosing the new
  file's version stages a different plan, so a plan asked for [with the resolutions](#resolutions) has a
  different token, and that is the token an install with those resolutions takes.
- The plan reads the tenant in four steps, each its own snapshot: the tenant's documents, a plan of A, a
  plan of B, and the plan of the effective document. A write between two of them gives a plan that mixes
  states, and nothing in the plan binds them. An install does not trust a plan: it stages the plan of the effective document again inside its own
  transaction, and applies only if that plan has the token it was given. The items are not made again there
  ([below](#expectplan)).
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

## Installing an upgrade

`POST /api/config/packages/install` with an `upgrade` object upgrades the package the tenant runs to the
file in `document`. Without `upgrade` the call is what it was: another version answers 409. `expectHash`
stays required and is checked first.

```json
{
  "document": { },
  "expectHash": "9f2c...",
  "upgrade": {
    "expectPlan": "4be1...",
    "allowDestructive": false,
    "resolutions": { "contentTypes/post": "keep", "workflows/digest": "remove" },
    "from": { }
  }
}
```

| Field | Rule |
| --- | --- |
| `expectPlan` | Required, 64 hex characters: the `token` of a plan of this file asked for with these `resolutions` ([below](#expectplan)). |
| `allowDestructive` | Optional, `false` when left out. Allows the destructive changes of the plan `expectPlan` names, and no others. |
| `resolutions` | Optional. An object from `section/key` to `keep`, `overwrite` or `remove`, at most 1000 entries. |
| `from` | Optional. The file of the installed version, for a record that keeps none. Its hash has to be the record's. |

### expectPlan

`expectPlan` is the `token` a plan answers for the same file and the same resolutions. Ask for it with
`POST /api/config/packages/plan`, which takes the same `resolutions` (and `from`), and read
`upgrade.token`. A plan asked for with resolutions lists the choice made on each item (`resolution`) and
plans what that choice does, so a choice that adds a destructive change, such as an overwrite that drops a
role capability, is in that plan and in its token. The plan without resolutions does not cover it.

The install stages the plan of the effective document again inside its own transaction, and commits only
when the token of that staged plan, with the items and both hashes, is the `expectPlan` it was given. If the
staged plan differs (the tenant edited a document so that a change reads differently, a section changed,
other resolutions, another file), the answer is 409, the message says to plan again, and nothing is
applied. `allowDestructive` therefore covers only the destructive changes the reviewed plan holds.

One limit: the items, and the reading of which documents the tenant edited since install, are made before
that transaction from the tenant as it was then. An edit by someone else that lands during the install
request and leaves the text of the staged plan the same (a role's description, for example) is not seen, and
the new file's value replaces it.

### Resolutions

An item that needs a decision (`outcome: needs-resolution`) takes `keep`, which leaves the tenant's
version, or `overwrite`, which puts the new file's version in its place. An item for a key the new file
drops takes `keep` or `remove`. A resolution is not needed for any other item, and one for such an item is
refused.

In a plan or an answer made with resolutions, an item keeps `needsResolution: true` and `outcome:
"needs-resolution"`, since it is an item that needs a decision, and carries `resolution`, the decision the
request made for it. An item is still open only when it has no `resolution`.

A key is matched as the plan matches it (`BlogPost` and `blogpost` are one content type), and two keys for
one item are refused. An unknown key, a key that is not `section/key`, a value that is not one of the three,
a value the item does not take, and more than 1000 entries are each a 400 that names the problem, for the
plan and for the install, and nothing is applied.

### What an upgrade answers

| Status | When | Applied |
| --- | --- | --- |
| 200 | The upgrade was applied and recorded, or the same file is already installed (the no-op, nothing written). | Yes, or nothing to do |
| 400 | A bad body, `resolutions` that cannot be read, a requirement of the file that is not met, a platform role or rule, `upgrade.from` that is not the installed file. | No |
| 403 | The caller lacks a capability ([below](#what-an-upgrade-needs)). The answer says which. | No |
| 409 | The plan moved or `expectPlan` is not its token, an item needs a decision and `resolutions` has none for it, the plan is destructive and `allowDestructive` is not set, a [data step](#what-runs) would rewrite or read more than 5000 entries, a convert meets a value it cannot convert, a module's data step ends with an error, the tenant's entries are not the ones the plan counted, the steps ran past 30 seconds, a field change is running on a type a step names, a step does not fit the content type as the tenant holds it, the file is a downgrade, the record keeps no file and `upgrade.from` is not sent, the tenant runs no package, or the record changed while the upgrade applied. | No |

Every 409 and 403 applies nothing and writes `config.refused`. So does a 400 the handler gives after it
read the body (an unmet requirement, a bad header, a resolution that names no item, an `upgrade.from` that
is not the installed file). A 400 from the request check, before the handler runs (a missing or malformed
`expectHash` or `expectPlan`, `resolutions` with a bad key, value or count), writes none. A downgrade (an older version than the
record) is a 409 whatever else the request says. An item that needs a decision and has none is a 409 that
lists up to 20 of them, and the rest of the upgrade is not applied either: it is all or nothing.

### What is recorded

The configuration, the record, the kept file and the audit entry commit in one transaction. The record is
updated, not replaced: who installed it and when, and the first install's name, stay. The version, title,
hash, requirements, core version and sections become the new file's, and `previousVersion`, `upgradedAt` and
`upgradedBy` are added (`GET /api/config/packages` answers them). The kept file becomes the new file, so the
next upgrade compares with it. A failure in any section rolls all of it back.

`package.upgraded` is written with the name, both versions, both hashes and counts (created, changed,
removed, kept, overwritten, destructive, resolutions). `config.refused` carries the status, the counts, the
package name, the new version and hash, and the name and version of the package the tenant runs. The refusals of an install of
another version, with or without `upgrade`, carry the same. No file body, no document and no secret is in either.

### What a connector removal does to secrets

A connector the new file drops is removed as `DELETE /api/connectors/{slug}` removes it: it is marked
deleted. Its stored secrets are not erased. They stay, encrypted and unused, until the connector is erased
or restored. The item says so in its `details`, so consent to the removal is consent to that text. Erase the
connector to remove the secrets.

### Races

The record is versioned by the store. The upgrade reads it again inside its transaction and requires it to
be the record the upgrade started from, and it updates that row. Two upgrades of one tenant at once apply
one and answer 409 for the other. A record deleted meanwhile is not written back, and answers 409.

### What an upgrade needs

The caller needs `manage_config` and, for every section the installed file or the new file names, both the
read and the write capability of that section, checked before the tenant's configuration is exported or planned. The record, the kept file and the roles
are read first, to know what the caller holds. The two
differ only for connectors (`view_connectors` to read, `manage_connectors` to write). A caller who may plan
may not be allowed to install, and the answer for each missing capability is a 403 that names it.

## Not in this version

A downgrade, a data step that creates entries or removes them, a directory of packages, licensing and a YAML form on the server. The command
line reads YAML and sends JSON.
