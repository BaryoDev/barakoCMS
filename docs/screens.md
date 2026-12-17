# Stored screens

A stored screen is a console screen an admin saves through the API, with no module code. It answers
in the same JSON shape as a module screen in `GET /api/modules` (`kind`, `slug`, `title`,
`contentType`, `route`, `fields`, `actions`, `order`), so one console renderer draws both. A list or form
answers the members a module screen has beyond those (`chartType`, `xField`, `series`,
`totalsFields`, `links`, `parameters` and `stats`, and `options` on each field) as null or empty, since it reads
its rows from a content type. A field's options are not derived from the content type yet. A dashboard
has no content type and answers `tiles` and `parameters` instead (see [Dashboards](#dashboards)).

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
| `GET /api/screens/{slug}/tiles/{tile}/data` | a signed-in caller listed on the dashboard | one tile's figures, computed for the caller ([Tile data](#tile-data)) |
| `POST /api/screens` | `manage_screens`, and `manage_queries` for a dashboard | saves a new screen, 409 when the slug is taken |
| `PUT /api/screens/{slug}` | `manage_screens`, and `manage_queries` for a dashboard | replaces a screen |
| `DELETE /api/screens/{slug}` | `manage_screens` | deletes it for good, 204 |

`manage_screens` is a system capability. SuperAdmin and Admin hold it by default. It is not offered
to an API key `cap:` scope. Holding it does not show a screen: a manager sees the screens their own
roles are on, and `?all=true` is how they see the rest.

An API key is refused on every screen route, a service principal's key included, with 403 and
"API keys are limited to the content API". Keys reach the content surface only, and `manage_screens`
is not a capability a `cap:` scope can grant. A save and a replace also check that the caller is a
stored person, because what a role may read is judged against a stored user.

Each write leaves one audit row: `screen.created`, `screen.updated` or `screen.deleted`, naming the
slug, kind, content type and the number of roles, and the caller. A dashboard's row also holds its number
of tiles, and never the slug of a query.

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

- `kind` is `list`, `form` or `dashboard`. The other module screen kinds are not available yet.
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

## Dashboards

A dashboard shows figures from saved aggregate queries ([connectors.md](connectors.md#aggregate-queries))
instead of rows of a content type. It has 1 to 12 tiles and up to 8 date parameters.

```json
{
  "slug": "sales",
  "title": "Sales",
  "kind": "dashboard",
  "roles": ["Manager"],
  "order": 0,
  "parameters": [
    { "name": "start", "type": "date", "label": "From" },
    { "name": "end", "type": "date", "label": "To", "default": "2026-12-31" }
  ],
  "tiles": [
    { "name": "paid", "kind": "number", "title": "Paid", "query": "orders-total", "measure": "total", "unit": "PHP", "from": "start", "to": "end" },
    { "name": "by-month", "kind": "chart", "title": "By month", "query": "orders-by-month", "chartType": "bar",
      "series": [ { "field": "total", "label": "Total", "unit": "PHP" } ], "from": "start", "to": "end" },
    { "name": "top", "kind": "table", "title": "By customer", "query": "orders-by-customer" }
  ]
}
```

- A dashboard names no `contentType`, `fields` or `actions`. Each is refused by name. A list or form sent to
  `POST` or `PUT` with `tiles` or `parameters` is saved and answered as it always was, whatever the JSON of the
  member, and nothing of them is stored: its row holds the same members as before. Both are read from the JSON
  body only, never from the query string or a form field. On a dashboard, a value that is not an array of objects
  of at most 16 KB of JSON whose members have their types is refused (`Each tile must be an object of at most 16 KB
  of JSON whose members have the types a tile takes.`). The route reads at most one item past each limit (13 tiles,
  9 parameters) and steps over the rest without reading them, so a longer array is refused as too many. In a
  config document a list or form that carries either, other than null or an empty array, is still refused and the
  member named (`tiles: a screen has no such property.` for an array of tiles).
- A tile has a `name` (a slug, unique in the dashboard), a `kind`, a plain `title` and the `query` slug of a
  live saved query of this tenant. `from` and `to` name declared parameters, and replace the start and end of
  the query's `range`. A tile that binds either needs a query that has a `range`.
- `number` takes a `measure` (the `as` name of a measure of the query) and an optional `unit`. The query has
  no `groupBy`, so its one figure is its total.
- `chart` takes a `chartType` (`line`, `bar`, `pie` or `donut`) and 1 to 8 `series`, each a `field` that is a
  measure of the query, with an optional `label` and `unit`. A pie or donut takes one series. The query has
  exactly one `groupBy`, which is the x axis.
- `table` takes nothing more. The query is any aggregate.
- A member that does not belong to the tile's kind is refused by name. A saved query that returns rows is
  not a tile source.
- A parameter is a `date`, a name of a letter then letters, digits and underscores (not `page`, `pageSize`,
  `sortOrder`, `sortBy`, `skip`, `take` or `access_token`, and unique ignoring case), an optional `label`,
  an optional `default` that is a real day written `yyyy-MM-dd` in the years 2 to 9998, and `required`.
  `choices` and `choicesRoute` are refused.
- A save with more than 12 tiles or 8 parameters is refused with the limit in the message. Nothing is cut.
  A dashboard counts in a tenant's 100 screens, and its roles are 1 to 20 as for any screen.

### Who may save one

A dashboard needs `manage_queries` as well as `manage_screens`, on `POST` and `PUT` and in a config
document. Without it the answer is 403 with one sentence, whatever the tiles name, so a person who manages
screens cannot probe, with a save, which saved queries exist or which fields they read. Saving or deleting a
list or form, and deleting a dashboard, need `manage_screens` only. A person who manages screens can still read
the query slugs a stored dashboard names and a `problem` sentence for each tile in the manager view (see below),
since that view shows what is stored.

### What a save checks against the queries

For each tile the saved query must exist in the tenant, not be deleted, be an aggregate, and fit the kind (a
number has no group, a chart has one, the measures it names are in the query, a bound parameter has a range
to move). Then every role the dashboard is for must be able to run every query it names: the query is
planned as each role, and a role with no Read rule on its content type or on a type a measure follows a
reference into, or one that cannot read a field the query groups, measures, filters or ranges on, refuses the
save, as the tile route would refuse that role. The sentence names the tile and the role. One
role of two failing refuses the whole dashboard. These sentences name the query's fields, which is why a save
needs `manage_queries`.

### What a read returns

A signed-in caller listed on the dashboard gets `kind: "dashboard"`, `contentType: null`, `route: null`,
empty `fields` and `actions`, its `parameters` (with empty `choices`), and `tiles`. A tile is `name`, `kind`,
`title`, `measure`, `unit`, `chartType`, `series`, `from` and `to`. It never names the saved query, a content
type, a filter or a group field. A title is shown to every role on the dashboard, so keep out of it what a role
may not know. A list or form has no `tiles` member.

With `?all=true`, and in the answer to a save, each tile also has `query` (the slug) and, when it cannot run
now, `problem`. This is the manager view, and a holder of `manage_screens` sees it without `manage_queries`.
`problem` is one sentence that says the query is missing, deleted, returns rows, lost a measure, changed its
grouping or lost its range. It is worked out from the stored query, with no planning.

A dashboard read returns the tiles' definitions and no figures. A tile's figures come from its own route, one
call for each tile ([Tile data](#tile-data)).

A saved query is never renamed, so a change to one meets a tile as follows: a save over its slug changes the
tile's figures, and `problem` says so when the measure, grouping or range the tile needs is gone. Deleting
a query is not blocked by a dashboard that uses it. The tile reads `problem` until the query is restored.

### Tile data

`GET /api/screens/{slug}/tiles/{tile}/data` runs the tile's saved query as the caller and answers:

```json
{ "tile": "by-month", "kind": "chart", "groups": ["Date"], "measures": ["total"],
  "count": 7, "truncated": false, "rows": [ { "Date": "2026-06", "total": 120.5 } ], "totals": { "total": 880.0 } }
```

`rows` and `totals` are what `POST /api/queries/{slug}/run` answers for the same caller and the same dates. A number
tile reads `totals[measure]`. `groups` and `measures` name the columns, which the tile itself does not.

- **The figures are the caller's.** The query runs under the caller's own field and row rules, never the
  dashboard's roles', so two callers of one dashboard can get different numbers. A caller who holds two roles gets
  the union of what their rules give. The route needs no capability, and a caller needs no `manage_queries`.
- **Who may call it.** A signed-in caller whose own roles are listed on the dashboard. A dashboard the caller is not
  listed on, a slug that is not a dashboard and a tile the dashboard does not have all answer 404, with the body of
  a slug that is not there, and with the same database reads, so the time does not tell them apart. That holds for a manager who is not on the dashboard's roles. An API key, a service
  principal's key included, is refused as on every screen route.
- **Parameters.** The console sends the days a person picked in the query string, as `yyyy-MM-dd`, named as the
  dashboard declares them. A tile that binds `from` or `to` to a parameter runs with that day in place of the start or
  end of its saved range. A tile that binds none runs its saved range as it is. A bound parameter with no value uses
  its `default`, and one that is `required` with neither is a 400. A name the dashboard does not declare, and a
  parameter this tile does not bind, are ignored and never echoed. A 400 names the parameter and never repeats its
  value. These are refused: a day that is not `yyyy-MM-dd` or is outside the years 2 to 9998, the same parameter
  sent twice, and a start later than the end. A day that falls past the other end of the tile's saved range (a start
  after its saved end, or an end before its saved start) is a 400 that names the parameter and gives no day. A start bound on a relative range such as `thisMonth` leaves the end of
  the range open.
- **At most 100 rows.** A table tile with more than 100 groups answers the first 100 in the query's own order, with
  `count` the real number of groups and `truncated: true`. `totals` cover every group. A chart tile with more than 100
  groups is a 400, "A chart shows at most 100 groups. Narrow the dates."
- **One fixed refusal.** Every refusal that comes from the saved query or from the caller's own rules is a 403 with
  one sentence, "This tile is not available to you.": the query is missing, deleted, now returns rows, lost the
  measure or range the tile needs or changed its grouping, a field or type the caller may not read, no Read rule on
  the type or a type it follows a reference into, an unknown time zone, or a stored tile that names a parameter its dashboard does not declare. The sentence
  is the same for each, so a caller learns nothing about the query, and a manager reads the reason as `problem` in
  the manager view.
- **Size of the work.** A refusal about the size of the work is a 400 with its own text, which says to narrow it: more than 1000
  groups, 30 seconds for a statement (a grouped tile runs two, the rows and then the totals), or a value too big for the
  database to compute with.
- **Rate limit.** 60 requests in 60 seconds for each signed-in user, with no queue for the window, a fixed number and not a setting. It is
  the built-in policy `screen-tile-data`, so a configured policy cannot take that name. One load of a 12 tile dashboard
  is 12 requests. A 429 follows the usual rate limit answer.
- **Fetches at once.** At most 4 of one user's tile fetches run at once, and up to 12 more of theirs wait for a place,
  enough for one dashboard. At most 20 run at once on the host, with 40 waiting. A fetch past either queue is a 429 with
  `Retry-After: 5`. A fetch that waits still counts toward the 60 a minute, and one whose caller disconnects leaves the
  queue. The numbers for a user are fixed. The numbers for the host are settings, `Screens:TileFetches:HostRunning` (20,
  and at least the per-user running cap) and `Screens:TileFetches:HostWaiting` (40, and 0 for no queue), and a host with a larger database
  connection pool can raise them, and a change needs a restart. See [configuration](configuration.md).
- Nothing is cached and the answer is sent `Cache-Control: no-store`, since the figures differ by caller. The route
  writes no audit row and no log line of its own.

### Tiles fed by a module

A module can add a data source for tiles with `IBarakoModule.ConfigureScreenTileSources` (see `MODULES.md`). A tile
that reads one carries `source` and `settings` in place of `query`:

```json
{ "name": "revenue", "kind": "number", "title": "Revenue", "source": "Shop.revenue", "measure": "total",
  "settings": { "region": "north" } }
```

The tile is still a `number`, `table` or `chart`, with the members and answer of that kind, so a console draws it as it
draws any other.

- **One or the other.** A tile names a `query` or a `source`, not both, and `settings` belong to a `source`. A source
  is the name a module registered, which starts with the module's name and a dot.
- **Settings are bounded.** At most 20 entries, a name that starts with a letter (letters, digits, dots, hyphens and
  underscores, 60 characters), a text value, and 4096 bytes of text in all (names and values as UTF-8). A save over
  the bound is a 400 that says which limit.
- **The source checks them.** A save, a plan and an apply ask the source whether its settings fit the tile, and
  say what it answers (at most 5 sentences for a tile, each cut to 300 characters). A source that is not installed
  is refused by name, so a document applied to a host without the module is a plan error that names the source. A
  source that throws while it checks is told as "could not check these settings", with none of its text.
  A dashboard that holds a module tile still needs `manage_queries` to save.
- **Who the source runs as.** The caller of the fetch, in the caller's tenant. The source gets the caller's principal,
  the tenant slug, the settings and the days the tile's parameters hold. Core decides who sees the dashboard,
  reads the parameters, applies the rate limit and the fetch caps below, cuts a table to 100 rows and refuses a
  chart of more than 100 groups or any tile of more than 1000. Core does not judge what the caller may read inside
  the module: the source must, since a screen is not access control.
- **A source that fails.** One that throws, or answers columns, rows or values its kind cannot draw, is a 500 with
  the fixed sentence "This tile could not be computed." and none of the source's text. One that takes longer than
  30 seconds is a 400 as for a query that does ("The tile took longer than 30 seconds. Narrow it with a filter or
  a date range."). The source's token is cancelled then. A timeout the source raises itself (its own client or
  database) is a failure of the source, a 500 as above, and not the tile's limit.
- **A source that ignores its token.** The fetch keeps its place under the fetch caps until the source ends or its
  limit passes, whichever comes first, even when the caller leaves, so leaving and fetching again does not start more
  runs than the caps allow. After the limit the place goes back, so a source that never ends cannot hold up other
  tiles or other users, and a run still going is a stray of its source. A tenant with 4 strays of a source is not
  served that source: its tiles answer the 500 above at once until one of them ends, and other tenants are served.
  When the host holds 16 strays of a source, no tenant is. The log names the source once a minute. Other sources and
  tiles over saved queries keep working.
- **A source that is not installed** (the module was removed or switched off) answers 403 with "This tile is not
  available to you.", as a tile the caller may not read does. A tile name the dashboard does not have, and a
  dashboard the caller is not on, stay 404. The manager view says in `problem` that the module is not installed, and
  shows `source` and `settings` (a caller's answer shows neither).
- **Settings are not for secrets.** A holder of `manage_screens` can read them in the manager view, and an export
  writes them. Put a key in the module's own configuration, and name it in the settings if the source needs to
  pick one.
- **Config.** A module tile is written as `source` and `settings` and no `query`, and exports and applies back with no
  difference. The order the settings are written in is not a difference.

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

A stored screen (a list, a form or a dashboard) is a section of a config document, `screens`, so `GET /api/config/export`,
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
- The section runs after `contentTypes`, `roles`, `permissionRules`, `workflows` and `queries`, so a screen may
  name a type, a role, a rule, a workflow and a saved query the same document creates.
- A dashboard writes `tiles` and `parameters`, and no `contentType`, in its document. The saved queries it names
  are the `queries` section of the same document ([connectors.md](connectors.md#in-a-config-document)), so a
  tenant bundle or a package carries a dashboard with its queries. A tile that names a query the document holds
  resolves. When the document has a `queries` section and a tile names a query that neither the section nor the
  tenant has, the plan says so in the `screens` section: "neither the queries section of this document nor this
  tenant has a saved query 'x'." A document with no `queries` section keeps the save route's sentence ("no saved
  query 'x' exists in this tenant."). A tile that names a query of a `queries` section that has errors says the
  section is not applied, so the tile cannot be checked against it.
  A document that holds a dashboard needs `manage_queries` as well as `manage_screens`, and a caller without it gets
  a refusal in the `screens` section of a plan and 403 from an apply.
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
