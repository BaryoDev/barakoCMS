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
| `POST /api/config/packages/plan` | Reads the file, checks it, and answers the plan, the file's hash and the state. Writes nothing. |
| `POST /api/config/packages/install` | Applies the file and records the package. |
| `GET /api/config/packages` | The package the tenant runs, or `{ "installed": null }`. `hasBaseline` says whether the installed file is kept. |
| `DELETE /api/config/packages` | Forgets the record and the file kept with it. The configuration the package applied stays. Answers 204 even when there was nothing to forget. |

Plan and install take `{ "document": { ... } }`. Install also takes `expectHash`, which is required:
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
| `other-version` | The same package, another version. | 409. Upgrading is not supported yet. |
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
configuration afterwards does not change it, and the plan of a later install does not detect the edit.
A tenant erase deletes it with the rest of the tenant.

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

## Not in this version

Upgrading from one version to the next, a plan between two versions, detecting a tenant's edits,
steps that write data, a directory of packages, licensing and a YAML form on the server. The command
line reads YAML and sends JSON.
