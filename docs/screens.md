# Stored screens

A stored screen is a console screen an admin saves through the API, with no module code. It answers
in the same JSON shape as a module screen in `GET /api/modules` (`kind`, `slug`, `title`,
`contentType`, `route`, `fields`, `actions`, `order`), so one console renderer draws both. A stored
screen answers the members a module screen has beyond those (`chartType`, `xField`, `series`,
`totalsFields`, `links`, `parameters` and `stats`, and `options` on each field) as null or empty, since it reads
its rows from a content type. A field's options are not derived from the content type yet.

Screens a module declares in code are not here. A signed-in caller reads those at
`GET /api/modules/screens` ([module-inventory.md](module-inventory.md)), and a caller who may list
modules also reads them in `GET /api/modules`.

A screen is not access control. It says what to draw and for whom. Every action still goes through
its own endpoint, with that endpoint's checks, using the caller's own token. A screen that lists a
workflow action does not let anyone run the workflow, and a screen that lists a field does not let a
caller read it. The list below is what the screen adds and what it leaves alone.

## Routes

| Route | Needs | Does |
| --- | --- | --- |
| `GET /api/screens` | a signed-in caller | the screens whose roles include one of the caller's roles in this tenant |
| `GET /api/screens?all=true` | `manage_screens` | every screen of the tenant, with its role names in `roles` |
| `GET /api/screens/{slug}` | a signed-in caller | one screen, 404 when it is missing or hidden from the caller |
| `POST /api/screens` | `manage_screens` | saves a new screen, 409 when the slug is taken |
| `PUT /api/screens/{slug}` | `manage_screens` | replaces a screen |
| `DELETE /api/screens/{slug}` | `manage_screens` | deletes it for good, 204 |

`manage_screens` is a system capability. SuperAdmin and Admin hold it by default. It is not offered
to an API key `cap:` scope. Holding it does not show a screen: a manager sees the screens their own
roles are on, and `?all=true` is how they see the rest.

An API key is refused on every screen route, a service principal's key included, with 403 and
"API keys are limited to the content API". Keys reach the content surface only, and `manage_screens`
is not a capability a `cap:` scope can grant. A save and a replace also check that the caller is a
stored person, because what a role may read is judged against a stored user.

Each write leaves one audit row: `screen.created`, `screen.updated` or `screen.deleted`, naming the
slug, kind, content type and the number of roles, and the caller.

## The body

```json
{
  "slug": "front-desk",
  "title": "Front desk",
  "kind": "list",
  "contentType": "visit",
  "fields": [{ "name": "Name" }, { "name": "Reason", "label": "Why they came" }],
  "actions": [{ "name": "start", "label": "Start", "kind": "transition", "target": "Start" }],
  "roles": ["Receptionist"],
  "order": 0
}
```

- `kind` is `list` or `form`. The other module screen kinds are not available yet.
- `fields` are fields of the content type, 1 to 50, matched ignoring case and stored as the type
  spells them. The type is read from the content type, never sent.
- An action is a `transition` (the target is a transition of the type's lifecycle) or a `workflow`
  (the target is the name of one workflow that fires for the type). Up to 10.
- `roles` are role names or ids, 1 to 20, among the roles of this tenant and the platform roles.
  They are stored by id, so a rename changes nothing, and answered by name to a manager.
- A tenant holds at most 100 screens. A save past a limit says which one and why.
- Text is plain: a slug is 1 to 40 of `a-z`, `0-9` and `-`, a title or label up to 60 characters, and
  a control, line break or bidirectional character is refused, as for module screens. The check is on
  whole characters, so an invisible format character outside the basic plane (a tag character, for
  one) is refused with the same message. A JSON body with a lone surrogate escape is refused as an
  unreadable body before the text is checked.

## What a save refuses

- A field that any of the screen's roles cannot read: a sensitive field without `view_sensitive`, a
  field its `visibleToRoles` leaves out, a field the role's read rule does not list, and a role with
  no enabled read rule on the type at all. The refusal names the field and the role.
- A transition the type does not have, a workflow that does not exist, a workflow name that two
  workflows share, and a workflow that does not fire for the screen's type.

A workflow action is not refused for a role that cannot run workflows. It is left out of the answer
for any caller without `run_workflows`, and the run endpoint still answers 403 to them.

## What a read does

Read access is judged again at every read, so a later change cannot widen a screen. A caller whose
roles have no enabled Read rule on the screen's type gets the screen with no fields and no actions,
since a role with no rule at all would otherwise count as one that reads every field. For a caller who
is not reading as a manager, a field they cannot read now is dropped, a field or transition that was
removed from the type is dropped, and a workflow action is dropped without `run_workflows`, and when the workflow is deleted or switched off. With
`?all=true`, and in the answer to a save, the screen is shown as stored, so editing one does not lose
a field.

A screen a caller may not see is a 404 on get and absent from the list, the same answer as a slug
that is not there. `order` is renumbered from 0 among the screens the caller sees. `roles` is in
the answer for a manager only.

## In a config document

A stored screen is a section of a config document, `screens`, so `GET /api/config/export`,
`POST /api/config/plan` and `POST /api/config/apply` carry it, and so do a tenant bundle and a
solution package.

```json
{
  "version": 1,
  "screens": {
    "front-desk": {
      "title": "Front desk",
      "kind": "list",
      "contentType": "visit",
      "fields": [ { "name": "Name" }, { "name": "Reason", "label": "Why" } ],
      "actions": [ { "name": "start", "label": "Start", "kind": "transition", "target": "Start" } ],
      "roles": [ "Receptionist" ],
      "order": 0
    }
  }
}
```

- The key is the slug. A `slug` property is allowed only when it equals the key. A property a screen
  does not have is refused and named, so a typo is not skipped.
- `roles` holds role names, never ids. An export writes names, and an apply finds each role among the
  tenant's own roles and then the platform roles. A role the tenant does not have is an error that names
  the role, and nothing is written. A GUID is accepted, as the save route accepts it, but an export
  never writes one, except where the name would not find the same role when the document is applied (the
  apply trims an entry, takes one that reads as a GUID for an id, and finds the tenant's own role before a
  platform role of the same name, and refuses an entry over 100 characters or with a control or format
  character). That covers a platform role that shares its name with a tenant role, a name with spaces at its
  ends, a name that is itself a GUID, and a name the save route refuses. Such a role is written as its id and
  a line under `gaps` says so. A platform role's id is valid on this server only, so a document that holds one
  cannot be applied to another server without editing that role. A tenant role's id is valid in this tenant
  only, so a document that holds one cannot be applied to another tenant, on this server or another, without
  editing that role. A screen with no role cannot exist, so a screen whose roles are all deleted is
  not exported and is named under `gaps`. Because it is not in the export, a document that carries the
  export back plans the screen's deletion, which an apply makes only with `allowDestructive` (without it the
  answer is 409 and the screen stays). A package upgrade shows it in its notes as a change neither file
  names, "delete screen 'x'", and it needs the same consent. A screen with some roles deleted is
  exported with the rest.
- The section is checked by the code the save route uses, so a screen the route refuses is refused by
  a plan with the same words, in the form `'front-desk': roles: No role 'Receptionist' exists in this tenant.`
  Every screen in the document is checked on every plan and apply, up to 100 of them, whether or not it
  differs from the stored one. The type, role and workflow lookups and what each role may read are asked
  once per document, not once per screen. A document with more than 100 screens is refused before any is
  read. A plan lists 100 errors at most, then up to two more lines that count the errors and the screens
  left out. A plan answers 200 and carries a screen's errors in the `screens` section of its answer; an
  apply answers 400 for the same.
- The section runs after `contentTypes`, `roles`, `permissionRules` and `workflows`, so a screen may
  name a type, a role, a rule and a workflow the same document creates.
- An API key, a service principal's key included, gets 403 from export, plan and apply whatever the
  document holds: the config routes take a person's sign-in, and a key reaches the content API only.
  The section itself also judges a document that holds a screen for a stored person, as a save does. A
  caller that is not one gets the save route's message as a refusal in the `screens` section of a plan,
  and 403 from an apply. An empty section only removes screens and needs no person.
- `manage_screens` is the capability for export, plan and apply. A caller with `manage_config` and
  without it gets the section named under `withheld` on export, and 403 on plan and apply for a
  document that names it. A document without `screens` is not held to it.
- A stored screen the document leaves out is a destructive change: it is deleted when the apply is
  sent with `allowDestructive`, and a plan without it answers 409. A document that does not have the
  section leaves every screen alone. An export has the section only when the tenant holds a screen.
- An apply writes `screen.created`, `screen.updated` and `screen.deleted` entries to the audit log, as
  the routes do, and takes the per tenant lock a save takes before it writes, which it holds until the
  run ends. A plan that finds an error, or has nothing to write, does not take it. The engine runs a plan
  that has changes as a write it rolls back, so that plan takes the lock too.
- A seed file skips the section and says so, since it has no person to judge the roles against. Apply
  it afterwards with `POST /api/config/apply`.
- A solution package may carry `screens`. Its upgrade key is `screens/<slug>`, and the section
  converges: a package that has the section holds exactly its screens, and one that does not leaves
  the tenant's alone.

Two things to know when carrying screens between servers. A server older than this section refuses
an export that has `screens` and names the section. And a stored screen that has gone stale, for
example one that names a field since removed from its type, is exported as stored and then refused by
a plan of the same document, with the field named. A tenant bundle import, an apply of the export and
an upgrade that carries it back are refused until the screen is fixed or removed. The apply route does
not fix a stored screen for you.

The table `mt_doc_screens` is created by `migrations/6.0.0/screens.sql` on an existing database, and
`rollback-screens.sql` drops it. The section adds no table or column.
