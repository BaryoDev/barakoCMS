# Reporting which modules an instance runs

`GET /api/modules` answers one question: which modules did this instance see at startup, and which
of them run.

Nothing else reported it. A deployment is core plus whatever modules the host added or discovery
found, filtered by `BarakoCMS:Modules:Enabled`, and an operator, an agent or a client library all
needed the same answer for the same reason: a call into a module the instance does not run should
fail with a sentence rather than a bare 404, and "installed but off" is a different sentence from
"not installed".

## The response

```
GET /api/modules
Authorization: Bearer <token>
```

```json
{
  "items": [
    { "name": "Import", "contractVersion": 0, "enabled": true, "schemaState": "ready", "schemaChanges": [] },
    { "name": "Files", "contractVersion": 0, "enabled": false, "schemaState": "unknown", "schemaChanges": [] }
  ],
  "page": 1,
  "pageSize": 100,
  "totalItems": 2,
  "totalPages": 1,
  "hasNextPage": false,
  "hasPreviousPage": false
}
```

The usual collection envelope, not a bare array. Every collection endpoint in 4.x returns this shape
and the root type is frozen, so a bare array is not available even for a list this short.
`ListEnvelopeTests` holds that.

`name` is `IBarakoModule.Name`, verbatim, and it is the name the host registered under.

`contractVersion` is `IBarakoModule.ContractVersion`. Zero means the module stated no version, which
the contract accepts, so zero is an answer rather than a missing value. See `ModuleContract` for what
the number covers.

`packageId`, `packageVersion`, `category`, `description` and `glyph` are what the module says about
itself: the NuGet package it ships as and its version, a group from the closed set `Content`,
`Comms`, `Access`, `Platform`, `Insight`, `Business`, a one-line description, and an icon name from
the console's icon set. Each is null when the module declares nothing, and a category outside the
set is reported as null. They are optional additions to the item, not a breaking change. Every
first-party module declares all five.

`cards` lists the console cards the module declared and core accepted, each with `id`, `title`,
`route` and `refreshLabel` (null when the card has no refresh button). It is an empty array when the module declares none, when it breaks the card rules (see
[MODULES.md](../MODULES.md)), and always for a module that is not enabled.
It is an optional addition to the item, not a breaking change, so the admin API contract number did
not move. A console draws each card from its route and hides it on 401, 403, 404, 503 or any error.

`screens` lists the console screens the module declared and core accepted, and only those whose
`capability` the calling user holds, ordered by `order`. Each has `kind` (`list`, `form`, `detail`, `chart`, `table` or `stats`),
`slug`, `title`, `contentType` or `route` (the other is null), `fields` (`name`, `type`, `label`,
`options`), `actions` (`name`, `label`, `method`, `path`), `order`, the chart and table members
(`chartType`, `xField`, `series`, `totalsFields`), `links`, `parameters` and `stats`. `options` is a closed
list of `value` and `label` that a field carries, empty when it has none. `links` are controls on each
row that open another screen of the module: `name`, `label`, `screen` and `values` (`target`, `field`),
and a link to a screen the caller can not see is left out. `parameters` are values a person sets before
the screen loads and the console sends to its `route` as query string values: `name`, `type` (`string`,
`int`, `date` or `bool`), `label`, `default`, `required`, `choices` (`value`, `label`) and
`choicesRoute`. `stats` are the tiles of a `stats` screen, in order: `field`, `label`, `unit`,
`previousField` and `goodWhen` (`up`, `down` or null). The console reads each tile's number from the
screen's `route`, which answers one JSON object keyed by field name. All of them are empty or null
when the module declares none. See
[MODULES.md](../MODULES.md) for the rules. A field `type` is the field type registry's
canonical spelling, not necessarily what the module wrote. The array is sorted by the declared order,
and `order` is renumbered 0 to n-1 among the screens this caller sees, so a gap does not show that a
screen was left out. The capability itself is not returned. It is
an empty array when the module declares none, when every screen breaks the screen rules (see
[MODULES.md](../MODULES.md)), when the caller holds none of the capabilities, and
always for a module that is not enabled. It is an optional addition to the item, not a breaking change.
A screen only says what to draw. Core does not check that an action path belongs to the module beyond
its declared route prefix, and does not list core's own routes to keep a prefix away from them: a
module is installed code, the console calls the route with the caller's own token, and the route's own
permission check decides.

An admin can save screens of their own without module code: see [screens.md](screens.md). They answer
in this shape.

`BarakoCMS.FeatureFlags` is the first-party example: a `flags` list and a `flag` form, both gated on
`manage_feature_flags`, the capability its admin routes require. Its source is `FeatureFlagScreens.cs`.

`enabled` says whether the module runs in this process. False means the host added it or discovery
found it and `BarakoCMS:Modules:Enabled` left it off; its endpoints answer 404 and its data is still
in the database. A module that is not installed at all is not listed. See
[MODULES.md](../MODULES.md#choosing-which-modules-run).

`schemaState` is what the schema preflight found for the module at boot: `ready` when nothing it
registered would be refused by the store's `AutoCreate` policy, `needs-migration` when it wanted a
change to an existing database object, and `unknown` when the preflight did not run for it, either
because `BarakoCMS:Modules:SchemaPreflight` is off or because the module is not enabled and so
registered no schema. `schemaChanges` lists the existing objects it wanted to change by qualified
name, and is empty in every other state. A `CreateOnly` store refuses to boot on `needs-migration`,
so that value is only ever seen on a store that applied the change, which is the point: run the
check in development and read off what production would refuse. See
[MODULES.md](../MODULES.md#schema-preflight).

Today every first-party module but Email.Smtp and Pages answers zero for `contractVersion`: the
others do not override the property. So this endpoint confirms that a deployment picked a module up, and mostly
does not yet tell you which contract version it thinks it is talking to. That becomes useful as
modules start declaring one.

Items are ordered by name, ascending, always. `sortOrder` is inherited from the shared list request
and is not read here, so a client that sends `desc` still gets ascending. Registration order decides
which module configures services first, which is meaningful to the host and meaningless to a caller,
so two calls and two deployments of the same set agree on the order.

A host running no modules gets `items: []` and a 200. "None" is an answer, and a 404 would be
indistinguishable from a route that never shipped, which is exactly what a client library asking this
question is trying to tell apart.

## Screens for any signed-in caller

`GET /api/modules/screens` lists the module screens the caller may see, to any signed-in caller. It
needs no capability and no role, so a role that may use a module's screens and may not list modules
(`view_modules`) can still learn they exist. The gate on `GET /api/modules` does not change.

The answer is the paginated envelope, sorted by module name (ordinal), and the page size defaults to
the largest, as for the module list. Each item has exactly four members:

| Member | Is |
| --- | --- |
| `name` | the module's name, verbatim |
| `glyph` | the icon name, or null |
| `consoleRoutePrefix` | the path prefix its screens' routes and actions sit under, or null |
| `screens` | the same list `GET /api/modules` gives this caller for the module |

`screens` has the same filter, the same order and the same renumbering 0 to n-1 as in the module
list, because one class decides both (`ModuleScreenAccess`). Nothing else about the module is in the
answer: no contract version, package, category, description, schema state or cards. A module the
caller sees no screen of, a module that is not enabled and a module that declares no screen are not
in the list, so the route does not show that a module the caller cannot use exists. A caller who sees
none gets 200 with `items: []`.

Every response on the route, whatever its status, is sent `Cache-Control: no-store`, since the
answer differs by caller and a grant can be taken away. An API key is refused with 403 ("API keys are limited to the content API"), a read-only key
included, because the route has no capability a key scope could grant. A screen needs its
capability in the current tenant. A deployment wide screen, such as the Feature Flags ones, also
needs it through a global role, as in the module list. Screens an admin stored are not in this answer. They are at
`GET /api/screens` ([screens.md](screens.md)). Being a new route, it does not move the admin contract
number.

## What it does not report

Name, contract version, enabled, schema state and the objects behind it, the five identity fields, the cards, the screens and the route prefix they sit under, and nothing else. A module
knows its configuration section, its assemblies and therefore its file paths on the host, and none
of that is a fact about the module: it is a description of the deployment. `schemaChanges` names
database objects, which is the one deployment fact here, and it is there because the operator who
reads it is the one who has to apply the migration. `ModulesEndpointTests` asserts the property
names on each item are exactly `name`, `contractVersion`, `enabled`, `schemaState`,
`schemaChanges`, `packageId`, `packageVersion`, `category`, `description`, `glyph`, `cards`, `screens` and `consoleRoutePrefix`, so a field added later has to be added there too, in a line somebody reviews.

## Authorisation

The `view_modules` capability. Admin holds it by default, SuperAdmin satisfies it, and the
`SuperAdmin` and `Admin` role names are honoured as a legacy fallback only while
`Auth:LegacyRoleFallback` is true (it defaults to false). It is named for reading because the
endpoint answers with a few fields per module and manages nothing.
`RoleGateTests.No_core_route_gates_on_a_role_name` pins that no core route is left on a role name.

Not anonymous, and not reachable with an API key. A module list tells a caller which surfaces an
instance exposes, which is reconnaissance. `ApiKeyScopeProcessor` confines API keys to the content
surface and denies everything else, so this needs a human JWT: a CLI that wants it has to log in
rather than present a key.

