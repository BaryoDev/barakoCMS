# Writing a barakoCMS module

Core is espresso. Modules are what you add to it: water makes an americano, milk a latte, syrup a
flavoured one. You never modify the espresso to make a latte, you add to it, and that is exactly what
this contract lets you do and stops you doing.

If you are deciding whether your idea is a module or a change to core, the tests are in the
[README](README.md#module-or-core).

Never built one? [docs/your-first-module.md](docs/your-first-module.md) walks from a fresh clone to a
working module with tests, and links back here for each rule.

barakoCMS has an optional **module system** for layering self-contained features (import,
files, email providers, …) on top of the generic core, without forking it. Core stays lean; a host
opts into exactly the modules it wants.

## Using modules

Reference the package and restart. That is the whole install:

```sh
dotnet add package BarakoCMS.Files
```

```csharp
builder.Services.AddBarakoCMS(builder.Configuration);

var app = builder.Build();
app.UseBarakoCMS();
await app.ApplyMartenSchemaAsync();       // creates the schema, after checking the database role
await app.RunBarakoModuleSeedersAsync();  // runs each module's SeedAsync
```

`AddBarakoCMS` reads the application's dependency context (`DependencyContext.Default`, the
`deps.json` next to the host) and loads every library that reaches `BarakoCMS` or `BarakoCMS.Abstractions` through its
dependencies, directly or through another module (`BarakoCMS.Files.S3` references only
`BarakoCMS.Files`). An unrelated package is never loaded on the chance it holds a module. In each
one it looks for
public, top-level, concrete `IBarakoModule` types with a parameterless constructor, and registers
them ordered by type name so a build is reproducible. A private or nested implementation is not a
module anyone ships and is left alone. `AppDomain.CurrentDomain.GetAssemblies()` is not used,
because assemblies load lazily and a referenced module nothing has touched yet is absent from it.

**Marking a module assembly.** A library that references only `BarakoCMS.Abstractions` says it holds
modules with an assembly attribute from the contract:

```csharp
[assembly: BarakoModuleAssembly]   // namespace barakoCMS.Modules
```

or, in the project file, `<AssemblyAttribute Include="barakoCMS.Modules.BarakoModuleAssembly" />`.
The rule:

| The library | Scanned | Startup log |
| --- | --- | --- |
| References only the contract and carries the attribute | yes | nothing |
| References only the contract and does not carry it | no | one warning naming it, when it holds a module |
| Reaches `BarakoCMS` (attribute or not) | yes | nothing |
| Reaches neither | never loaded | nothing |

From 6.0.0 the attribute is required for a library that references only the contract. Without it
the library is not scanned and none of its modules is registered. 5.5.0 to 5.9.0 scanned it anyway,
and 5.9.0 warned. The startup log names each skipped library in one warning and says to add
`[assembly: BarakoModuleAssembly]`. None of its endpoints are mapped either. A library with no
module in it is left out without a warning. When `BarakoCMS:Modules:Enabled` names a module in such
a library, startup refuses, and the message names the library, until the attribute is added.
A library that reaches `BarakoCMS` is not affected. Every first-party module and the
`barakocms-module` template carry the attribute.

A module that needs constructor arguments, or a host that wants only the modules it names, adds
them by hand. What the callback adds keeps its place ahead of anything discovered, and discovery
skips a type the host already added:

```csharp
builder.Services.AddBarakoCMS(builder.Configuration, modules =>
{
    modules.Discover = false;                          // explicit list only; the default is true
    modules.Add(new BarakoCMS.Import.ImportModule());
    modules.Add(new BarakoCMS.Files.FilesModule());
});
```

`BarakoCMS:Modules:Discover=false` in configuration does the same for a host with no callback; what
the callback sets wins. A host published without a `deps.json` finds nothing and adds its modules
by hand. `modules.DiscoverFrom(typeof(SomeModule).Assembly)` still scans a named assembly.

Calling `AddBarakoCMS(config)` in a project that references no modules behaves exactly as before,
because modules are purely additive.

### Choosing which modules run

Discovery finds modules; configuration decides which run. `BarakoCMS:Modules:Enabled` is read as
an array or as one comma-separated string, matched against `IBarakoModule.Name` without regard to
case:

```json
{ "BarakoCMS": { "Modules": { "Enabled": ["Import", "Files"] } } }
```

```sh
BarakoCMS__Modules__Enabled=Import,Files
```

Three states, and they are different on purpose:

- **Unset.** Every module found runs, and the host logs one warning naming them and saying how to
  set the list. This is how every deployment behaved before the list existed, so an upgrade
  changes nothing.
- **Set to an empty string.** Core only. (An empty JSON array reads as unset, because the JSON
  provider produces no key for it; use `""`.)
- **Set to names.** Exactly those. A name that matches nothing refuses startup with a message
  listing the names available, because a typo that silently leaves a module off is worse than a
  boot that says what it knows. A module whose `DependsOn` names one you left off is refused the
  same way, by `DependsOn`'s own check.

A module enabled for the first time seeds on that boot: the seed runner reads the same
registrations the list filtered, seeds run on every start, and seeds are idempotent by contract.
`ModuleEnablementTests` holds this.

**Disabling leaves data.** Taking a module off the list stops its endpoints, services, schema
registration and seeding. Its tables and documents stay in the database untouched, and come back
as they were when it is enabled again. Nothing here drops anything.

`GET /api/modules` lists every module the host added or discovery found, each with `enabled`, so
"installed but off" and "not installed" can be told apart. See
[docs/module-inventory.md](docs/module-inventory.md).

An admin can also save console screens without module code, through `/api/screens`, in the same
shape as a module screen. See [docs/screens.md](docs/screens.md).

**Saying who a module is.** `PackageId`, `PackageVersion`, `Category`, `Description` and `Glyph` are
default members of `IBarakoModule`, all null unless you declare them, and `GET /api/modules` reports
them. `Category` is one of `ModuleCategory.Content`, `Comms`, `Access`, `Platform`, `Insight` or
`Business`; anything else is reported as null. `ModuleMetadata.VersionOf(GetType())` reads
`PackageVersion` from your assembly. Adding them does not move `ModuleContract.Version`.

**Console cards.** A module can ask the console to draw up to four small cards by overriding
`ConsoleCards` on `IBarakoModule`. A card is `new ConsoleCard(id, title, route)` (plus an optional `refreshLabel`): the route is a
path your module serves, and the console calls it with the caller's own credentials.

- `Id`: lowercase letters, digits and hyphens, 1 to 40 characters, starting with a letter or digit,
  unique within the module.
- `Title`: 1 to 60 characters after trimming, no control or format characters (so no bidi override or zero-width space).
- `Route`: `/api/` plus segments of letters, digits, hyphens and underscores, at most 200
  characters. No query, no `..`, no `//`, no scheme, no host, no backslash, and not under
  `/api/auth`. A route is not scoped to your module's own prefix, so name only routes your module serves.
- `RefreshLabel`: optional, null by default. When set, 1 to 24 characters after trimming, no control,
  format, line separator or paragraph separator characters. The console shows a button with this label.

The text of a title and a refresh label is judged by code point. A control, format, line separator or
paragraph separator character is refused wherever it falls in Unicode, tag characters outside the basic
plane included, and so is text that is not well formed UTF-16 (a lone surrogate). A card whose title or refresh label holds such a
character was kept in 5.10 and is dropped at start now, with one log line. Lengths count UTF-16 units.

A card that breaks a rule is dropped and a warning names the module and the card id. The module
still runs. Core lists the cards of an enabled module in `GET /api/modules` and nothing more.

The route answers with a `ConsoleCardContent`: `State` (`ok`, `empty` or `unavailable`, see
`ConsoleCardState`), `Text`, `Rows` of `ConsoleCardRow(Label, Value)`, an optional `Note` and an
optional `UpdatedAt`. A console cuts what is longer than text 1000 characters, 12 rows, label 60,
value 120 and note 200. Core does not serve this type, your route does.

**Visual parts.** A `ConsoleCardContent` can also carry optional visual parts as init properties,
so the constructor is unchanged: `Stats`, `Series`, `Bars`, `Checks`, `RowsLabel` and `Question`.
Parts are optional and additive. A console that does not know them ignores them, and a card without
parts draws as before. A part left null is not written to the JSON. A console reads parts only from
an `ok` answer, and drops a part that breaks a rule instead of hiding the card. Numbers must be
finite and 0 or more. The default JSON options refuse to write NaN or infinity, so a card holding
one fails to serialize and does not draw at all. Text longer than its limit is cut and kept. Text
that is empty or only spaces counts as broken, so leave an optional label null rather than `""`:
an empty `Value` drops its check and an empty `PreviousLabel` drops the series.

- `Stats`: up to 4 of `ConsoleCardStat(Label, Value, Previous, Format, Total, GoodWhen)`. `Label` is
  cut to 40 characters. `Format` is `count` (the default) or `percent`. `GoodWhen` is `up`, `down` or
  null. A stat with another format or `GoodWhen` is dropped.
- `Series`: one `ConsoleCardSeries(Label, Points, PreviousLabel)` with 2 to 31 points. More than 31
  drops the series, and so do fewer than 2 valid points. A point is `ConsoleCardPoint(Date, Value,
  Previous)` with `Date` a real day as `YYYY-MM-DD`. The previous line is drawn only when every point
  has a `Previous`.
- `Bars`: one `ConsoleCardBars(Label, Items)` of up to 8 `ConsoleCardBar(Label, Value)`.
- `Checks`: up to 6 of `ConsoleCardCheck(Label, Tone, Value)`. `Tone` is `ok`, `warn` or `bad`, and a
  check with another tone is dropped. `Value` is an optional detail of 1 to 120 characters.
- `RowsLabel`: 1 to 40 characters, default `Details`. It names the disclosure that holds the rows and
  applies only when a stat, series, bar or check part is drawn. A longer label falls back to the default.
- `Question`: `ConsoleCardQuestion(Route, Placeholder, MaxLength, MaxTurns)`. `Placeholder` is 1 to 60
  characters, `MaxLength` a whole number from 1 to 1000 (default 500), `MaxTurns` a whole number from
  0 to 20 (default 10). `Route` follows the card route rules (so never under `/api/auth`) and must
  share the card route's first two segments, such as `/api/orders`. A question that breaks a rule is
  dropped and the rest of the card still draws.

Question box wire contract. The console sends `POST` to the question route with
`{ "question", "turns", "timeZone" }`. `turns` are earlier messages, oldest first, each
`{ "role": "user" | "assistant", "text" }`, from answered exchanges only. `MaxTurns` counts
messages, so a question and its answer are 2, and the list always starts with a user message.
An odd `MaxTurns` therefore sends one fewer. The console
drops the oldest turns until the body is under 7 KB. The route answers
`{ "answer", "refused", "sources"?, "sourceLabels"?, "window"?: { "from", "to", "zone" }, "generatedAt"? }`.
The console cuts `answer` to 2000 characters and draws it as plain text. Errors show fixed copy:
429 shows "Try again in N seconds" (`Retry-After` clamped to 1 to 3600, and "Try again shortly." when
the header is missing or not a number of seconds, such as an HTTP date), 400 or 413 shows "That was too long. Clear the conversation and try again.",
and anything else shows "Questions are not available right now." The route enforces its own
permission and its own rate limit.

```csharp
new ConsoleCardContent("ok", "Orders today", [new ConsoleCardRow("Open", "3")])
{
    Stats = [new ConsoleCardStat("Orders", 42, Previous: 36, GoodWhen: "up")],
    Checks = [new ConsoleCardCheck("Carrier feed", "ok")],
    Question = new ConsoleCardQuestion("/api/orders/question", "Search orders"),
};
```

A card with a `RefreshLabel` gets a button. Clicking it sends `POST` to the card's route with no body.
The route answers like its GET with a `ConsoleCardContent`, or with 429 and a `Retry-After` header.
A route that declares a label must accept POST and enforce the same permission on it. The POST may do
work the GET avoids, since it is how a person asks for a fresh card. The POST may start paid or slow
work, so rate-limit it and answer 429 with `Retry-After` when a caller asks too often. If a click gets
any other answer than a `ConsoleCardContent` or 429, the console keeps the card it already shows and
puts a short muted line under it. It does not hide the card. The hide rule below is for the GET only.

The card only names where to look. Your route must enforce its own permission, because anyone who
can read `GET /api/modules` sees the route. A console hides the card when the route answers 401,
403, 404, 503 or anything it cannot read, so a caller without the right sees no card, not an error.

```csharp
public IReadOnlyList<ConsoleCard> ConsoleCards =>
    [new ConsoleCard("recent-reports", "Recent reports", "/api/reports/summary", "Refresh")];
```

**Console screens.** A module can ask the console for screens of a closed set of kinds by overriding
`ConsoleScreens` on `IBarakoModule`. A module picks a kind and fills in its parameters. It does not
describe positions, styling or components. A need outside the set means the set gets one more kind,
for every module, not free-form layout. A screen is `new ModuleScreen(kind, slug, title, capability)`
plus init properties:

- `Kind`: `list`, `form`, `detail`, `chart`, `table` or `stats` (`ModuleScreenKind`). Anything else drops the screen.
- `Slug`: lowercase letters, digits and hyphens, 1 to 40 characters, unique within the module.
- `Title`: 1 to 60 characters after trimming, no control or format characters. Every title, label, unit and
  option value on a screen is held to the same rule, judged by code point: a control, format, line
  separator or paragraph separator character is refused wherever it falls in Unicode, tag characters
  outside the basic plane included, and so is text that is not well formed UTF-16 (a lone surrogate).
  Lengths count UTF-16 units.
- `Capability`: the capability a caller must hold to see the screen, lowercase letters, digits and
  underscores, at most 60 characters. Required, so no screen is open to every caller who can list
  modules. A screen is not access control: every route it names still checks its own permission.
- `ContentType`: a content type the screen shows or saves to. `Route`: a GET path your module serves
  for the rows or the record. Set one as the source, not both.
- `Fields`: up to 50 of `ModuleScreenField(Name, Type, Label)`. `Name` is the JSON property name a renderer reads from the route's JSON (camelCase by default, such as `rolloutPercent`), or the field name of the content type, not the C# property name. `Type` is a name from the content
  model's field type registry (`string`, `int`, `money`, `datetime` and so on). An unknown type drops
  the screen. Names are unique within the screen.
- `Actions`: up to 10 of `ModuleScreenAction(Name, Label, Method, Path)`. `Method` is `POST`, `PUT`,
  `PATCH` or `DELETE`. `Path` is `/api/` segments, where a segment may be a `{name}` placeholder, at
  most 200 characters, never under `/api/auth` (the auth route check ignores case).
  A `{name}` placeholder in `Path` is filled from the row's field of the same name, so every placeholder
  must be one of the screen's field names (exact match) or the screen is dropped with a warning.
- `DeploymentWide`: default false. Set it when the module's routes accept the capability only through a
  global role, not through a membership in one tenant (a table stored once for the whole deployment, as
  Feature Flags does). `GET /api/modules` then lists the screen only to a caller who holds `Capability`
  through a global role, the check those routes make, so the screen does not lead to a 403.
  The global check grants the capability's Admin legacy roles too, as `PlatformScope.HoldsGloballyAsync` does
  for Feature Flags. A module whose routes name other legacy roles should check that its screens match.
- `Order`: nav position, 0 or more, lower first. Ties keep declared order.
- `ChartType`, `XField`, `Series`: the parameters of a `chart`. `TotalsFields`: the parameter of a
  `table`. `Stats`: the tiles of a `stats` screen. See below. A screen of another kind that sets one is dropped.
- `Parameters`: up to 8 values a person sets before a screen with a `Route` loads. `Links`: up to 10
  controls on each row of a `list` or `table` that open another screen of the module. A field can
  also carry `Options`, a closed list of values and labels. See "Parameters, links and options" below.

What each kind needs: a `list` or `detail` needs a source and at least one field. A `form` needs at
least one field and either a `ContentType` to save to or at least one action. A `chart`, a `table` or
a `stats` screen needs a `Route`, see the next three paragraphs.

**Chart and table: the route computes the aggregates.** The console never sums, groups or averages.
Your route does that and returns the result, and the screen only says how to show it. There is no
aggregate function in the descriptor, so there is nothing for the console to get wrong, and the
numbers on screen are the numbers your route (and its permission check) produced.

A `chart` reads a series from a `Route` (a GET under the prefix). The route returns an array of rows,
one per point, each with the `XField` property and one property per series, named by the JSON the route
sends. The parameters:

- `ChartType`: `line`, `bar`, `pie` or `donut` (`ModuleScreenChartType`). Anything else drops the screen.
  A pie or a donut takes one series, with `XField` as the label of each slice.
- `XField`: the name of one of the screen's `Fields`. Any type.
- `Series`: 1 to 8 of `ModuleScreenSeries(Field, Label, Unit)`. `Field` names one of the screen's fields,
  and that field must have a numeric type (`int`, `decimal` or `money`, aliases included). `Label` and
  `Unit` are optional, 1 to 60 characters after trimming (`Unit` is shown with the values, such as `PHP`).
  A field appears in at most one series.

A `table` reads rows and their totals from a `Route`. The route returns an object with the rows and a
`totals` object keyed by field name, with a value for each field in `TotalsFields`:

- `Fields`: the columns, in order, as for a list.
- `TotalsFields`: the names of the columns that have a total, at least one, each a numeric field of the
  screen. The route puts the total of each in `totals`, for example `{ "rows": [...], "totals": { "debit": 1200.50 } }`.

A `stats` screen shows a few headline numbers as tiles. The route returns one JSON object keyed by field
name, and each tile reads one number from it:

```csharp
new ModuleScreen(ModuleScreenKind.Stats, "traffic", "Traffic", "view_reports")
{
    Route = "/api/reports/traffic",
    Fields = [new("visitors", "int"), new("visitorsPrevious", "int"), new("bounceRate", "decimal")],
    Stats =
    [
        new ModuleScreenStat("visitors", "Visitors", null, "visitorsPrevious", ModuleScreenGoodWhen.Up),
        new ModuleScreenStat("bounceRate", "Bounce rate", "%", null, ModuleScreenGoodWhen.Down),
    ],
}
```

```json
{ "visitors": 120, "visitorsPrevious": 100, "bounceRate": 42.5 }
```

- `Stats`: 1 to 8 of `ModuleScreenStat(Field, Label, Unit, PreviousField, GoodWhen)`, drawn in order, one
  tile each. The screen needs at least one field.
- `Field` names one of the screen's fields, of a numeric type (`int`, `decimal` or `money`, aliases
  included), with no `Options`. `Label` and `Unit` are optional, 1 to 60 characters after trimming, plain text.
- `PreviousField`, when set, names another numeric field with no options that holds the value to compare
  with. It is not `Field`. A field name appears once across all the `Field` and `PreviousField` entries
  of the screen.
- `GoodWhen` is `up` or `down` (`ModuleScreenGoodWhen`), or null. It says which direction of change is
  good news, so the console picks the tone.
- A `stats` screen takes no chart type, x field, series, totals fields or links, and a screen of another
  kind that sets `Stats` is dropped. It may declare `Parameters` (a date range, say) and `Actions`.
- The route is a GET at a fixed path. It answers an object whose values are finite numbers, negative
  allowed, under the names the tiles use. It computes every number. The console shows the value, the
  `Unit`, and when `PreviousField` has a value it shows the change from it as plain display arithmetic,
  with no percent when the previous value is missing or zero. A missing or non-numeric value hides that
  tile. The route must answer a request that sends none of its parameters.

The `Route` of a chart, table or stats screen is a fixed path: a `{name}` placeholder in it drops the screen, because
the console has no row to fill it from. Screen titles, field labels, series labels and units are text,
never markup, and a console must draw them as text. A console that meets a screen kind it does not
know skips that screen.

Field names in `XField`, `Series`, `TotalsFields` and in the `Field` and `PreviousField` of a stat match a
field name exactly, case included. A chart, table or stats screen with no `Route` (a `ContentType` source
has no route to compute anything), a `Route` outside the prefix, an unknown `ChartType`, a missing or
unknown `XField`, a series, totals or stat field that is not one of the fields or not numeric, or a
totals field named twice, is dropped with a warning.

**Parameters, links and options.** Three members let a screen take input and lead to another screen
without free-form layout.

- `Options` on a `ModuleScreenField(Name, Type, Label)`: a list of `ModuleScreenOption(Value, Label)`.
  The console shows the label in place of the raw value of a cell, and offers the options as the choices
  of a form field. Only on a `string`, `int` or `choice` field, and not on a field a chart plots, a
  table totals or a stat reads, as its value or its previous value (the `XField` of a chart may have them). At most 50 in a list and 200 in a screen, fields
  and parameter choices together. A `Value` is 1 to 40 characters with no control, format, line
  separator or paragraph separator characters and is unique in its list. On an `int` field it is an integer without a plus sign or
  leading zeros. The console matches the cell's JSON text to `Value` ordinal (`0` to `"0"`, `true` to
  `"true"`), and a cell with no match shows its raw value. A `Label` is 1 to 60 characters of plain text.
- `Parameters` on a screen: up to 8 of `ModuleScreenParameter(Name, Type, Label)` with `Default`,
  `Required` and `Choices`. The console sends each as `name=value` in the query string of the screen's
  `Route`, using the person's value or the `Default`, and leaves it out when it has neither. Allowed on
  a screen with a `Route` that is not a `form`. `Type` is `string`, `int`, `date` or `bool`
  (`ModuleScreenParameterType`). `Name` is a field name pattern, unique ignoring case, and never `page`,
  `pageSize`, `sortOrder`, `sortBy`, `skip`, `take` or `access_token` (any case), nor a `{placeholder}`
  of the route. A `Default` and every choice `Value` fit the type: `date` is a real day written
  `yyyy-MM-dd`, `int` is base 10 with an optional minus and at most 9 digits, `bool` is `true` or
  `false`, `string` starts with a letter or digit then letters, digits and `. _ : + -`, at most 40
  characters. A default can not be "today": it is a literal, and a route that wants today answers a
  missing value with today. `Choices` (at most 50, `string` or `int` only) must hold the `Default` when
  both are set. `Required` is a hint that the console asks for a value before it calls the route, and
  it is allowed with no `Default`.
- `Links` on a `list` or `table`: up to 10 of `ModuleScreenLink(Name, Label, Screen)` with `Values`, up
  to 50 of `ModuleScreenLinkValue(Target, Field)`. `Field` is a field of this screen, read from the row.
  When `Screen` is a `form` of the same module, each `Target` is one of its fields and the form opens
  filled from the row. With no values it opens blank, a "new" link. When `Screen` is any other kind,
  each `Target` is one of its `Parameters` and the value is sent as that parameter. A `Screen` that is
  not a kept screen of the module, or is the screen itself, or a `Target` the other screen does not
  have, drops that link with a warning and the screen stays, since the cause may be a target dropped for
  its own reason. A link is checked after every screen is validated, so declaration order does not
  matter. No link value goes into a `{placeholder}` of a route.

A link to a screen the caller can not see is left out of what that caller reads, on both routes, so the
target's slug appears nowhere in their answer.

**A route must answer a request with none of its parameters, with its own defaults.** An older console
sends none, and a `Required` parameter must not make the route fail for it.

**What a console must do with these values.** Core bounds only what the module declares. A value a
person types, or a link carries from a row, is data. A console builds the query with a URL API that
encodes the name and the value, puts it only in the query string of `Route` (never in the path, the host
or a new URL), sends a link value only when it is a string, a number or a boolean of at most 200
characters, and draws every value it shows as text. The route validates what it receives, since it is
the module's code and the caller's own token reaches it. Form prefill is memory, not URL: a console must
not put prefill values in a URL it logs or shares, since a row can hold an email address. Core can not
enforce either rule.

`ChoicesRoute` on a parameter names a GET route of the module in place of a fixed `Choices` list, for a
list that is only known at run time (the sites a tenant added). It is allowed on a `string` or `int`
parameter and not together with `Choices`. It follows the rules of a chart's `Route`: under the prefix,
with no `{placeholder}`, no query string and no fragment. The route answers a JSON array of
`{ "value": ..., "label": "..." }` and it answers at most 200 entries and only what the calling person
may see, since the route is the module's code and core never calls it. A console shows at most the first
200, treats every `value` as data (a string or number of at most 200 characters, encoded with a URL API)
and every `label` as plain text, and shows a plain input for the parameter when the route answers an
error or a shape it can not read. A `Default` is allowed and is not checked against that list. It is
not counted in the 200 options of a screen.

Override `ConsoleRoutePrefix` (for example `/api/reports`) to say where your own routes live. Every
action `Path` and a screen `Route` must be at that prefix or under it. Core does not check that the
prefix is yours, and does not list core's own routes to keep it away from them: a module is installed
code, the console calls the route with the caller's own token, and the route's own permission check
decides. A module with no prefix can declare no action and no route.

Core checks these rules when it builds the module list. A screen that breaks one is dropped and a
warning names the module, the slug and the reason. The module's other screens and cards still show. At
most 12 screens per module are kept. `GET /api/modules` lists `screens` for an enabled module, only the
ones whose capability the caller holds, in the order you declared with `Order`, and `[]` for a module
with none. The `order` in the answer is renumbered 0 to n-1 among the screens the caller sees, so a gap
does not show that another screen exists. A field `Type` is returned in the field type registry's own
spelling (`Integer` comes back as `int`). The answer carries `chartType`, `xField`, `series` and
`totalsFields`, `links`, `parameters` and `stats` on every screen, and `options` on every field: null and empty
lists for a screen that does not use them. Adding the members, the kinds, the chart and table
parameters, the options, parameters and links, and the stats kind does not move `ModuleContract.Version`: they are
init properties with a default on records, and no member of `IBarakoModule` changes. A module built
against an older package keeps working and sends none of them. A module that sets these members
needs a core that has them. On an older core it fails when its screens are read: a module that builds
them in the `ConsoleScreens` getter shows no screens and the host logs one warning that names the
module (reading them threw `TypeLoadException`), and a module that builds them in its constructor or a
field initializer stops the host from starting. The package reference to this version of
`BarakoCMS.Abstractions` is what keeps the two together.
Each module in the answer also has `consoleRoutePrefix`, the `ConsoleRoutePrefix` the module declared
(`/api/feature-flags` for Feature Flags), so a console can scope a screen's actions to the module's own
routes instead of guessing from the first path. It is null when the module declares none, when the
prefix broke the rules above, when the module is not enabled, and when the caller sees none of the
module's screens. It is an added response field, so the HTTP contract numbers do not move.

```csharp
public string? ConsoleRoutePrefix => "/api/reports";

public IReadOnlyList<ModuleScreen> ConsoleScreens =>
[
    new ModuleScreen(ModuleScreenKind.List, "reports", "Reports", "view_reports")
    {
        ContentType = "report",
        Fields = [new ModuleScreenField("title", "string"), new ModuleScreenField("amount", "money")],
    },
    new ModuleScreen(ModuleScreenKind.Chart, "monthly", "Monthly amounts", "view_reports")
    {
        Route = "/api/reports/monthly",
        ChartType = ModuleScreenChartType.Bar,
        XField = "month",
        Fields = [new ModuleScreenField("month", "string"), new ModuleScreenField("amount", "money")],
        Series = [new ModuleScreenSeries("amount", "Amount", "PHP")],
    },
    new ModuleScreen(ModuleScreenKind.Table, "ledger", "Ledger", "view_reports")
    {
        Route = "/api/reports/ledger",
        Fields = [new ModuleScreenField("account", "string"), new ModuleScreenField("debit", "money"), new ModuleScreenField("credit", "money")],
        TotalsFields = ["debit", "credit"],
    },
];
```

The `monthly` route answers `[{ "month": "2026-11", "amount": 1200.5 }, ...]`. The `ledger` route answers
`{ "rows": [{ "account": "Cash", "debit": 900, "credit": 0 }], "totals": { "debit": 900, "credit": 0 } }`,
with the totals worked out in the route.

`GET /api/modules` needs `view_modules`, so a role that may use a module's screens and may not list
modules reads `GET /api/modules/screens` instead. It needs no capability, only a sign-in, and an API key
is refused. It answers the paginated list, sorted by module name, with one item for each enabled module
of which the caller sees at least one screen. An item has `name`, `glyph`, `consoleRoutePrefix` and
`screens`, and nothing else about the module. `screens` is what `GET /api/modules` gives the same
caller for that module: the same filter, the same order and the same renumbering. A module with no
visible screen, a module that is not enabled and a module with no screens are not in the answer. The
answer is sent `Cache-Control: no-store`. Stored screens are not in it, they are at `GET /api/screens`.
It is a new route, so the HTTP contract numbers do not move.

`BarakoCMS.FeatureFlags` is the worked example: see `FeatureFlagScreens.cs`. It sets
`ConsoleRoutePrefix` to `/api/feature-flags`, declares a `list` screen of flags (source route
`/api/feature-flags/admin`, with toggle and delete actions) and a `form` screen that saves to the same
route, and gives both the capability its admin routes require (`manage_feature_flags`) and
`DeploymentWide`, so a screen shows for exactly the callers whose routes would answer. Its toggle and
delete paths use `{key}`, filled from the `key` field of the row. A test keeps every screen through the
catalogue with no warning and checks each route and action against the routes the host serves.

A module made from the `barakocms-module` template starts with the same shape: a `list` screen of its
notes (the template's `GET` route) and a `form` screen that saves one (its `POST` route), each gated
on the capability its route requires. See `ModuleNameScreens.cs` in the template.

### Schema preflight

Production runs `AutoCreate.CreateOnly`, which creates a missing table with its indexes and never
alters an existing one. A module whose `ConfigureSchema` only adds its own tables therefore boots on
any database, and every first-party module is in that position today. A module that adds an index
to a table that already exists used to fail at startup inside Marten, several layers down and
without the module's name.

On boot, before the schema is applied and before anything seeds, the host now asks Marten for the
migration it would apply and attributes every object in it to a module by the assembly its document
type ships in (the module's own, plus `SchemaAssemblies`), or to core. It logs one line per module
saying which objects are new and which existing ones would change. When the store is `CreateOnly`
and a module wants a change to an existing object, startup stops with a message naming the module,
the object, the policy that refuses it, the ids of any migration that module ships and this
database has not had (with `db-migrate`, the command that applies them), and the two other ways
out: apply the change first with `db-patch`
(see [docs/upgrading-to-4.0.md](docs/upgrading-to-4.0.md)), or run the store with
`AutoCreate.CreateOrUpdate`, which this host uses when `ASPNETCORE_ENVIRONMENT` is `Development`.
Core's own deltas are logged and then left to Marten, whose message that document already covers.

A module has no way to reach an object it does not own: `ConfigureSchema` refuses a document type
from an assembly the module did not declare. A change to a core object is therefore never
attributed to a module, and a change reported against a module is always to a table that module owns.

`BarakoCMS:Modules:SchemaPreflight` switches it. Unset means on for a `CreateOnly` store and off
otherwise, so a development store that applies the change anyway behaves as before. `false` keeps
today's behaviour everywhere and leaves the refusal to Marten. `true` on a `CreateOrUpdate` or
`All` store runs the check and refuses only what that policy refuses too, so a change to an
existing object is reported instead of refused. That is how a developer sees what production would
refuse before deploying: `GET /api/modules` reports it as `needs-migration` with the object names.
`ModuleSchemaPreflightTests` covers these cases.

## Contract version

Core states which version of the module contract it implements:

```csharp
ModuleContract.Version           // 2
ModuleContract.MinimumSupported  // 2
```

Declare what your module was written against:

```csharp
public int ContractVersion => ModuleContract.Version;
```

**What the contract covers.** Every member of `IBarakoModule`, the shape of `IModuleSchema`, and the
order in which core calls them. Nothing else. A module that reaches past those into core's own
services is not using the contract, and the version says nothing about it.

**Where it stands.** Version 1 is every release before 6.0. Version 2 is 6.0, which removed the
members that named a Marten type: `IBarakoModule.ConfigureMarten`, the session form of
`IBarakoModule.SeedAsync`, `ModuleSeedContexts`, `IContentLifecycleHook.OnBeforeSaveAsync`, the
session on the hook context, `CapabilityDefaults.GrantAsync(IDocumentSession, ...)` and
`ModuleCapabilities`. `MinimumSupported` moved with it, because a module built against version 1
overrides members core no longer calls. [docs/upgrading-to-6.0.md](docs/upgrading-to-6.0.md) gives
the replacement for each. `ModuleContractArchitectureTests` holds that no public member of
`IBarakoModule`, `IContentLifecycleHook`, `IContentHookContext`, `IModuleSeedContext` and
`CapabilityDefaults` names a Marten type, and lists the helpers outside them that still do, each
with its reason.

**What moves the number.** Removing a member, changing a signature, changing when core calls a
hook relative to the others, or moving the place in the request pipeline where `ConfigureApp`
middleware runs (see [Middleware](#middleware)). Adding a member with a default implementation does
not, because a module compiled against the previous version keeps working.

**It is not the CMS version, deliberately.** Core can go 3.21 to 4.0 without touching the contract,
so a major does not force every module to rebuild. From 6.0, a change that moves the number waits
for a major. A minor only adds members with a default implementation, which leaves the number where
it is (see [docs/versioning.md](docs/versioning.md)).

**Unstated is accepted, unless the assembly says it is old.** The default is `0`, meaning the module
did not say. Every module written before the field existed declares nothing, so core does not refuse
a module for stating no version. It reads the assembly instead. A module is refused at startup, by
name, before anything is registered, when it states a version core cannot honour, and also when it
states none and its assembly references `BarakoCMS.Abstractions` below 6.0.0, which is every module
built for 5.x. A module that declared `ContractVersion => ModuleContract.Version` against 5.x states
1, because the constant is read at compile time, so it is refused the same way. The message lists
the members that were removed and links the upgrade guide. A module built before the contract
package existed references `barakoCMS` alone and is refused only if it overrides a removed member,
`ConfigureMarten(StoreOptions)` or the session `SeedAsync`, because those would never be called.
Core logs one line at start naming the modules that stated no version.

A library that cannot load at all is not refused, because discovery has already skipped it: a hook
with only the old `OnBeforeSaveAsync` fails with a `TypeLoadException`, and so does a class that
implements `ConfigureMarten` explicitly. The host warns once per such assembly, and when it was built
against an older module contract the warning says so, says to rebuild it and links the upgrade guide.
The module is left out, and the host refuses to start only if the enabled list names it. Rebuild every
module against 6.0, and declare `ContractVersion`.

**Checking what an instance loaded.** `GET /api/modules` lists the modules a running instance
saw, each with the contract version it declared and whether it is enabled, so an author can confirm
a deployment picked up their module and which version it thinks it is talking to. It is SuperAdmin
or Admin, and it reports the name, the contract version, the enabled flag and the schema preflight
state and nothing else. A
discovered module goes through the same contract check as one the host added, and the refusal names
the module, the version it declared and the range core accepts. See
[docs/module-inventory.md](docs/module-inventory.md).

### The version of your own endpoints

`ContractVersion` is about what your module compiles against. A module that serves endpoints has a
second, unrelated number: the version of the JSON and status codes those endpoints answer with,
which is what a console or a renderer calling them depends on.

```csharp
public int HttpContractVersion => 1;
```

Move it when you remove or rename a response field, change a field's type or a status code, or
start refusing a request you used to accept. Adding an optional field does not move it. It is
independent of core's own HTTP versions and of your package version, and it covers every endpoint
you ship wherever the route is mounted: a module route under `/api/public/` moves this number, not
core's delivery number. A change core makes to something every route shares, such as the error
body, does not move it either, since the number is compiled into your package.

The default is `0`, meaning unstated. Core does not check the number. It reports it as
`httpContractVersion` on each entry of the `modules` part of `GET /api/meta/describe`, which lists
enabled modules to callers who may read `GET /api/modules`. A module the enabled list left off is
not in that list.

### Capabilities outside a request

A module that works without a request (a background job, a digest) must resolve the capability set,
not invent one. Use `ICapabilityResolver` from `BarakoCMS.Abstractions`: `ForPrincipalAsync` for a
key or service principal, `ForUserAsync` for a user. It applies the same rules the gate does, so a
disabled principal or a suspended tenant gets an empty set. One difference: it ignores
`Auth:LegacyRoleFallback` (role names in a JWT, which it cannot see), so on a deployment with that
flag on it can return less than the gate grants. Pass the result to
`INeedsYouSource.ReadAsync` to read the needs-you items. See [docs/overview.md](docs/overview.md).

## Writing a module

The contract ships as [`BarakoCMS.Abstractions`](BarakoCMS.Abstractions): `IBarakoModule`,
`IModuleSchema`, `ModuleContract`, the documents and events under `barakoCMS.Models` and
`barakoCMS.Events`, the service interfaces under `barakoCMS.Core.Interfaces`, and the workflow
extension points. It does not reference the core, so it cannot grow a dependency on the host by
accident. Namespaces are unchanged, so a module already built on `BarakoCMS` needs no edit.

A module can compile against `BarakoCMS.Abstractions` alone, with no reference to `BarakoCMS`.
`BarakoCMS.Email.Smtp` does: its package pulls in 59 packages instead of 148, and the host still maps
its endpoints and registers its services. It must carry `[assembly: BarakoModuleAssembly]` (see
discovery above), or discovery skips it and the startup log says so.
What the contract does not hold stays in core: a module that reads content through the
services in `barakoCMS.Infrastructure.Services`, for example, still references `BarakoCMS`. Two
contract members came from this work: `IMfaService.CreateChallengeToken` mints the second-factor
challenge, and `IPublicBaseUrl` answers the deployment's public base URL.

Implement `IBarakoModule` (all members but `Name` have default no-op implementations, so implement
only what you need):

```csharp
public sealed class MyModule : IBarakoModule
{
    public string Name => "MyFeature";

    // Register DI services. `config` is YOUR OWN section, Modules:MyFeature, not the app root.
    public void ConfigureServices(IServiceCollection services, IConfiguration config)
    {
        var apiKey = config["ApiKey"];              // reads Modules:MyFeature:ApiKey
        services.Configure<MyOptions>(config);      // or bind the whole section
    }

    // Register your own document types. `schema` accepts only types from assemblies you ship.
    public void ConfigureSchema(IModuleSchema schema)
    {
        schema.For<MyDocument>().Index(x => x.SomeField);
    }

    // Add middleware. It runs after tenant resolution, authentication and UseAuthorization.
    // A response header is written as the response starts, not before next: see Middleware.
    public void ConfigureApp(IApplicationBuilder app)
    {
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers["X-My-Feature"] = "on";
                return Task.CompletedTask;
            });
            await next(context);
        });
    }

    // Endpoints ship in your assembly and are auto-discovered (defaults to this assembly).
    public IEnumerable<Assembly> EndpointAssemblies => new[] { GetType().Assembly };

    // Seed idempotent baseline data (roles, reference data).
    public Task SeedAsync(IModuleSeedContext context, CancellationToken ct)
        => Task.CompletedTask;
}
```

### Ordering

Modules are configured in the order they were registered, and that order decides who wins when two
modules touch the same DI registration. If yours must run after another, say so:

```csharp
public IEnumerable<string> DependsOn => ["Files"];
```

Modules are sorted before anything runs. Independent modules keep their declared order, so a build
is reproducible. A dependency that is not registered is refused by name, and a cycle is refused with
the cycle printed.

`BarakoCMS.Files.S3` is the real example: it replaces the storage `BarakoCMS.Files` registers, and
`RemoveAll` only removes what is already there.

`DependsOn` is ordering only. It does not register the other module for you, and it does not let you
reach into its services.

### Schema

`ConfigureSchema` accepts only document types from assemblies your module ships. Reaching for a
core type, or another module's, throws at registration and names the module, the type and where it
came from.

```text
Module 'Files' tried to configure the schema for 'barakoCMS.Models.Content', which ships in
'barakoCMS'. A module may only configure document types from its own assemblies (BarakoCMS.Files).
```

If your document types live in a **separate assembly** you ship, declare it:

```csharp
public IEnumerable<Assembly> SchemaAssemblies => new[] { GetType().Assembly, typeof(MyDocument).Assembly };
```

`SchemaAssemblies` is separate from `EndpointAssemblies` deliberately. One list would mean widening
endpoint scanning also widens what you may configure, so listing an assembly to have its endpoints
found would grant permission to re-map that assembly's documents.

The older `ConfigureMarten(StoreOptions)` received the same options object core configured, so a
module could re-map core documents, change tenancy or alter the event store. It is removed in
barakoCMS 6.0 with module contract version 2: the host no longer calls it, and a module that
declares contract version 1 is refused at start (see [Contract version](#contract-version)).

Migrating is two edits:

```diff
- public void ConfigureMarten(StoreOptions options)
+ public void ConfigureSchema(IModuleSchema schema)
  {
-     options.Schema.For<MyDocument>().Index(x => x.SomeField);
+     schema.For<MyDocument>().Index(x => x.SomeField);
  }
```

#### Events and projections

A module registers its own event types and projections through the same `IModuleSchema`:

```csharp
public void ConfigureSchema(IModuleSchema schema)
{
    schema.For<Ticket>().MultiTenanted();
    schema.AddEventType<TicketIssued>();
    schema.AddProjection<TicketProjection>(ProjectionLifecycle.Inline);
}
```

The ownership rule is the one `For<T>()` follows: the event type, the projection and the document
the projection writes must all come from the module's own assemblies. Events are stored under the
alias `{module}.{event}` (module name in kebab case, class name in snake case), so `TicketIssued`
in a module named `Queue` is `queue.ticket_issued`. Renaming the class changes the alias, so treat
an event class name as part of your stored data.

Events are partitioned per tenant. Mark a projected document `MultiTenanted()` so it is too.

A host older than 4.9 throws `NotSupportedException` from both methods.

#### Documents that are not stored per tenant

A document the module maps with `SingleTenanted()` sits in one table for every tenant, so the host
cannot tell whose rows it holds. Say which, in `ConfigureSchema`, so a tenant's data can be counted
and later exported or erased as one unit:

```csharp
schema.For<Ticket>().SingleTenanted();
schema.TenantKeyed<Ticket>(slug => x => x.TenantSlug == slug);   // its rows carry the tenant
schema.NotTenantOwned<Badge>("one row per person, across tenants");
```

`TenantKeyed` takes the filter that selects one tenant's rows, from the slug. A document keyed by
the slug itself uses `slug => x => x.Id == slug`. A document stored per tenant needs nothing. A
single tenanted document with neither call is reported by the host's tests, and by the inventory
that erase will read. Both methods take only the module's own types, and name no Marten type. A host
older than this release throws `NotSupportedException`.

`NotTenantOwned` is about the table. A row kept per person can still hold personal data of members who
belonged only to a tenant that is erased, and the tenant's count does not include it.

A value of a tenant that sits on a row that is not the tenant's, such as a tenant list on a shared
row, is removed by an `ITenantEraseCleanup` the module registers in `ConfigureServices`. The host calls
each one in a scope for the tenant being erased, after the tenant's rows are gone, with the slug and a
batch size, until it answers zero, so it removes what is there and answers zero when nothing is left. Its
`Name` is the key its count is kept under. A feature flag, for example, is one row for the deployment,
and the erase takes the erased slug out of its tenant list. A flag that listed only that slug is
switched off and not left with an empty list, which means every tenant.

The host calls every `ITenantEraseCleanup` when it cleans up a scratch tenant too: a short lived tenant it
makes to run something in isolation, whose slug is `cfgtest_` and 20 lowercase hexadecimal characters. The slug
has an underscore, so it is never a tenant handle, and the call comes after every run and from a janitor, so a
cleanup that acts outside the database runs once for each run. A cleanup must not throw for a slug that is not a
handle, because a throw leaves the scratch tenant uncleaned and it is tried again every pass. Do nothing when
`ScratchTenants.IsScratch(slug)` is true unless you hold rows for it, and answer zero.

#### What a tenant export does with a module's documents

A full tenant export (`docs/tenant-export-import.md`) writes each document type of a tenant as it is stored, so
it needs to know which ones hold a secret. Say so in `ConfigureSchema`, for every document the module owns:

```csharp
schema.TenantExport<Ticket>(TenantExportMode.Include);
schema.TenantExport<Gateway>(TenantExportMode.Include, null, nameof(Gateway.ApiSecret));   // dropped by name, counted
schema.TenantExport<Cache>(TenantExportMode.Exclude, "rebuilt from the tickets, and large");
```

`Include` writes the rows as stored. The fields named after it are left out of every row, and each is counted
under `redactedFields` in the manifest. `Exclude` needs a reason, and the rows are counted under `notExported`.
A document the module owns with no declaration makes the export refuse, and the host's inventory test fails for
it, so a type added later cannot reach an archive by accident. Never `Include` a document that holds a secret
without dropping it: a protected value is not safe to write either, since it is key material under the host's
key ring. A host older than this release throws `NotSupportedException` from `TenantExport`.

Bytes the module keeps outside the database go through `ITenantExportContributor`, registered in `ConfigureServices`
with `services.AddScoped<ITenantExportContributor, YourContributor>()`. There is no default registration. The
host calls each one in a scope opened for the tenant. `WriteAsync(writer, slug, ct)` writes named entries with
`writer.WriteAsync("files/{id}", ...)`, asks `writer.Has(name)` first so an entry written by an earlier run is not
written again, stops at an entry boundary and answers false when `writer.ShouldPause` is true (the host calls it
again), and names what it could not write with `writer.NoteMissing(name)`. `EstimateBytesAsync` is optional and
lets the request be refused before work starts when the archive would pass the size limit. The Files module
implements it for the bytes of stored files.

#### Realtime topics

A module names the groups of its own events a client may follow, and the capability needed to read each:

```csharp
public void ConfigureTopics(IModuleTopics topics)
{
    topics.Add("desk.tickets", "read_queue", typeof(TicketIssued), typeof(TicketCalled));
}
```

Topic names are lower case words joined by dots or dashes, unique across all modules. Only event types from the module's own assemblies may be listed. A bad declaration stops the host at startup. The capability shows up in `GET /api/capabilities` with the module as its source, so a role can grant it.

Clients read a topic through `GET /api/changes` and hear about new events through the realtime hub. See `docs/realtime.md`.

#### Workflow triggers

A module names the things it knows happened, so a workflow can listen for them:

```csharp
public void ConfigureWorkflowTriggers(IModuleWorkflowTriggers triggers)
{
    triggers.Add("forms.submitted", "A orderor submitted a form.");
}
```

Names are lower case words joined by dots or dashes, with at least one dot, and unique across all modules. Core's own triggers (`Created`, `Updated`, `Deleted`, `Published`, `Unpublished` and `transition:<name>`) are single capitalised words or carry the transition prefix, so a module name never collides with one. A bad or duplicate name stops the host at startup. A workflow saved on a name nobody registered is refused with 400, and the error lists the names that may be chosen.

Fire the trigger from the request's scope, on a stored entry:

```csharp
var queued = await services.GetRequiredService<IWorkflowTriggers>()
    .FireAsync("forms.submitted", submission, ct);
```

It queues a run of every switched-on workflow on that trigger and the entry's content type whose conditions the entry meets, in the scope's tenant only, and commits them through the scope's session. A module cannot fire core's triggers or one it did not register: both throw `ArgumentException`. The runner loads the entry again by id when each action runs, so fire on an entry that is stored. A host older than 5.0 never calls `ConfigureWorkflowTriggers` and has no `IWorkflowTriggers`.

#### Workflow actions

A module adds the action types a workflow can run, named under the module:

```csharp
public void ConfigureWorkflowActions(IModuleWorkflowActions actions)
{
    actions.Add<PostItemAction>("Sample.PostItem");
}
```

The type starts with the module's `Name` and a dot (case sensitive) and has a name after the dot. It may not be one core owns (`Email`, `SMS`, `Webhook`, `CreateTask`, `UpdateField`, `Request`, `Conditional`, `ForEach`, `Wait`, `Decision`) or one any module already added. Any of those stops the host at startup with an error naming the module and the type. The class implements `IWorkflowAction`, which has one member to write, `RunAsync(parameters, content, ct)`; it has no default. It is created per run from the request's services, and its `[WorkflowActionMetadata]` is what `GET /api/workflows/actions` lists under the prefixed type. A workflow that names a type nobody added is refused with 400. A host older than 5.1 never calls `ConfigureWorkflowActions`.

#### Workflow wait triggers

A module adds what a `Wait` step can wait for, named under the module the same way:

```csharp
public void ConfigureWorkflowWaits(IModuleWorkflowWaits waits)
{
    waits.Add<PaymentSettledTrigger>("Sample.PaymentSettled");
}
```

The kind starts with the module's `Name` and a dot, and may not be `EntryState`, `EntryField`, `ActionLink` or `Poll` (core's own) or one another module added; either stops the host at startup. The class implements `IWorkflowWaitTrigger`: `OpenAsync` says what to watch (a key, an optional value, and a description with no personal data, since it is served by the runs API), `Validate` may refuse parameters at save, and `IsMetAsync` says whether the wait is already met, which is asked before the run parks, after it is stored, and again when the deadline passes. Set `ChecksCurrentState` to true when `IsMetAsync` reads the truth as it is now, and a signal then only says "look again". One signal asks `IsMetAsync` once per expected value and `Baseline`, so the answer has to depend on the wait's kind, key, `Expect` and `Baseline` only. `WorkflowWaitTarget.Baseline` is for a trigger that compares against a moment in the past (core's `ActionLink` keeps the run's start in it, read from the new `WorkflowContext.RunStartedAt`, which is null for a context built outside a run): the runner copies it onto `WorkflowWait.Baseline`, at most 200 characters (a longer one fails the step), which is never served, is blanked in a tenant export and is cleared when the step ends, so a hash of data can live there and not in `Expect`. A wait with no baseline has null for both. The module wakes the runs with `IWorkflowWaits.SignalAsync(kind, key, value, occurredAt, ct)`. A signal for a trigger that does not check the current state is ignored for a wait that began after `occurredAt`. A host older than this never calls `ConfigureWorkflowWaits`, and cannot run a `Wait` step. A trigger can also poll, for a service that cannot call back: `WorkflowWaitTarget.PollEvery` (a `TimeSpan`, from one minute to 24 hours, at most 500 polls in the step's `Timeout`) makes the runner call `IWorkflowWaitTrigger.PollAsync(context, wait, ct)` when each poll comes due and once more at the deadline, and the trigger answers with `WorkflowPollResult.Waiting()`, `Done(outputs)`, `Failed(reason)` or `Bad(outcome, httpStatus)`. `PollAsync` is a default member that says `Waiting`, so a trigger written before it compiles unchanged. A poll must be safe to repeat, since a node that stops in the middle of one makes it again (the one at the deadline is not made again, and the step ends `Unknown`), and has ten seconds. The runner keeps the time of the next poll and the count, a poll is not an attempt, and three bad ones in a row fail the step. Both `WorkflowWaitTarget.PollEvery` and `PollAsync` are additive, so `ModuleContract` is unchanged. See `docs/workflow-runs.md`.

#### Dashboard tile sources

A module adds a data source for dashboard tiles, named under the module the same way:

```csharp
public void ConfigureScreenTileSources(IModuleScreenTileSources sources)
{
    sources.Add<RevenueSource>("Shop.revenue");
}
```

The name starts with the module's `Name` and a dot, and uses letters, digits, dots, hyphens and underscores (3 to 120 characters). A name outside the prefix or one another module added stops the host at startup with an error naming the module. A tile of a dashboard that names it (`source: "Shop.revenue"`, with `settings`, a map of text, in place of `query`) is still drawn as a `number`, `table` or `chart`, so a console learns nothing new. A host older than this never calls the member, and a module built before it compiles without it (a default member, so `ModuleContract.Version` stays 2).

The class implements `IScreenTileSource`. Core makes a new instance for each call, so a constructor may take services. `Validate` gets one made from the request's services, and `ComputeAsync` gets one made from a scope of its own that lasts until the task ends. An instance that is `IDisposable` or `IAsyncDisposable` is disposed after the call. `Validate(settings, shape)` is called when a dashboard is saved or planned, with at most 20 entries of at most 4096 bytes in all, and returns one sentence for each problem (core shows at most 5 for a tile, each cut to 300 characters, and shows a throw as a fixed sentence). `shape` says the tile's kind, `measure`, `chartType` and series names, and whether it binds `from` or `to`. `ComputeAsync(context, ct)` answers a `ScreenTileData`: `Rows`, `Totals`, and the names of the `GroupColumns` and `MeasureColumns`, the shape a saved aggregate answers. A number tile has no group column and names a measure the answer has, a chart has one group column and its series are measure columns, a table is free. A name is a letter then letters, digits and underscores (24 columns at most), every row and total key is a declared column, and a value is null, text, a boolean, a number, a date or time or a GUID.

The source runs as the caller of the fetch: `context.Caller` is the signed-in principal, `context.Tenant` the tenant slug, and `context.From` and `context.To` the days the tile's parameters hold. It must judge what that caller may read itself. A dashboard's `roles` only say who sees the dashboard, and a screen is not access control. Core cuts a table to 100 rows, refuses a chart of more than 100 groups and any answer of more than 1000 rows, counts the fetch under the same per-user rate limit and the same cap on fetches that run at once as a tile over a saved query, and gives the source 30 seconds, after which the token is cancelled and the caller is answered with a 400. A source that throws, or answers a shape its kind cannot draw, is a 500 with a sentence core wrote and none of its text. A timeout the source raises itself (its own client or database) is a failure of the source, a 500, not the tile's limit. A source that ignores its token goes on after the answer. The fetch gives its place back when the source ends or its limit passes. A run still going past the limit counts as a stray of its source (a caller who leaves early does not make one, but the fetch keeps its place under the cap until the source ends or its limit passes, so leaving and fetching again cannot start more runs than the cap allows). A tenant with 4 strays of a source, or a host with 16, answers the 500 at once for that source, without starting it, until one ends, and another tenant is served below the host's 16. Other sources and query tiles keep working, so write a source that honours the token. `settings` are readable by a holder of `manage_screens` and are written to a config export, so they are not for secrets. A host that does not have the module answers a stored tile of it with the 403 "This tile is not available to you." (the manager view says the module is not installed), and a config document that names it is a plan error that names the source. See `docs/screens.md`.

#### Config test kinds

A module adds a kind of expected outcome and a kind of `when` event to the test cases of a configuration (see
[docs/config-tests.md](docs/config-tests.md)). A case that uses one runs through `POST /api/config/test` and the checks
before an apply, in the scratch tenant of the run, and nowhere else.

```csharp
public void ConfigureConfigTests(IModuleConfigTests tests)
{
    tests.AddEvent("Shop.closeDay", new CloseDayEvent());
    tests.AddExpectation("Shop.reportSent", new ReportSentExpectation());
}

internal sealed class ReportSentExpectation : IConfigTestExpectation
{
    public IReadOnlyList<string> Validate(JsonElement value) =>
        value.TryGetProperty("times", out var times) && times.TryGetInt32(out _) ? [] : ["times is required, and is a number."];

    public Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct)
    {
        var wanted = value.GetProperty("times").GetInt32();
        var sent = judgement.Captured.Count(i => i.Kind == "Shop.report");
        IReadOnlyList<ConfigTestDifference> result = sent == wanted
            ? []
            : [new ConfigTestDifference($"{wanted} report(s)", $"{sent} report(s)")];
        return Task.FromResult(result);
    }
}
```

A case then writes `"when": { "event": "Shop.closeDay", "day": "2026-12-01" }` and `"expect": { "Shop.reportSent": { "times": 1 } }`.

- **Names.** A key starts with the module's `Name` and a dot, and has a name after the dot. It may not be one core
  reads (`emails`, `sms`, `requests`, `entries`, `runs`, `queries`, `created`, `published`, `builds`, `none`, `skipped`
  for `expect`, and `save`, `transition`, `schedule` for `when.event`), or one a module added before. Any of these stops the
  host at startup with an error that names the module and the key. A key in a case that no module added is the same
  error it always was: `expect.<key>: a test case has no such field.`, and an unknown `when.event` lists the known ones.
- **The fields.** An event takes its own fields beside `event` (as a JSON object in `IConfigTestEventContext.Fields`),
  and none of `entry`, `type`, `data`, `transition` and `now`. An expectation takes any JSON value under its key. Core
  keeps unknown keys of `expect` and `when` as they were written, so the case round trips through export and apply.
  A case names at most 10 keys of modules in `expect`.
- **Validate.** Each kind has a `Validate` that is called when the case is planned or applied, with no tenant, no network
  and no clock. Return one sentence for each problem (at most 5 are kept, each cut to 300 characters and cleaned of
  credentials). `Validate` runs inline when a case is planned and has no time limit of its own, so keep it cheap.
- **Held to the scratch tenant.** A kind is an instance the module makes, so it takes no service from the host, and what
  it is handed holds no service provider, no session, no store and no tenant (a test of the contract checks the type
  names). An expectation gets a `ConfigTestJudgement`: the captured items (emails, SMS, requests, the items an event
  recorded, and the entries, messages and builds the case left), the workflow runs and the state of each entry, as plain
  data with every text cleaned. An event gets `IConfigTestEventContext`, which can save an entry as the system actor
  through the checks a save faces, queue the workflows of an entry for a trigger, and record an item in the capture of the
  run, all in the scratch tenant, one call at a time. Core builds the context only for a scope whose slug and session are a
  scratch tenant's, and refuses before the module's code runs for any other. A recorded item has to be of a kind that starts
  with the `Name` of the module that added the event and a dot (not the part of the event's name before its first dot, so a
  module `Files.S3` and a module `Files` do not share one), so a module cannot record an `email` that an `emails`
  expectation would count. It is at most 100 characters, has at most 20 fields, and each field name is at most 100.
  Core hands a kind no real tenant and no real sender. A kind is the module's own code, so one that sends by its own means
  (a client it builds itself) sends for real, and core cannot see it. Everything the event
  saves or queues is captured as a save, a transition or a schedule sweep is, and the drain, its attempt cap and its
  deadline apply to the workflows it queued.
- **When a kind fails.** An exception from `Validate`, `RaiseAsync` or `JudgeAsync` fails the case (or the plan) with a
  sentence core wrote ("the module's code ended with an error, and its text is not shown"). The exception's text is
  not in the answer, the audit entry or the log, and the log line names the exception type only. A call that does not end
  within the case time (`Config:Tests:CaseTimeoutSeconds`) fails the case, and core stops waiting for it even if it ignores its
  token or blocks its thread before the first await. The event has the time of a case to itself, and the kinds a case
  judges share one more, which starts once the workflows have ended: what the entries given and the workflows took is not
  theirs. A call that would start with none of that time left is not started, and the case is reported as not run. A thread a
  kind blocks and never frees costs that thread until the host restarts: core stops waiting, it cannot stop it. Each call core
  stopped waiting for and that is still going counts, and a tenant with 4 of them, or a host with 16, starts no more calls of
  kinds: the call is refused with a sentence core wrote ("not started, since too many calls of modules are still going") until
  one of them ends. When core stops waiting for an event, the context ends, and a call the event makes after that throws
  `ObjectDisposedException` and saves nothing. A `TimeoutException` a kind raises itself is an error of the kind, not the
  case time. A failing case lists at most 20 differences, those of the kinds a module added among them. A kind that answers `null` fails the case. At most 10 differences come back from one kind, and every text it
  returns is cleaned and cut. The same instance runs every case, possibly at once, so keep no state of a case in it.
- **Sending.** A kind has nothing to send with. A workflow the event queues runs its actions under the rules of
  "Sending from a module while a config test runs" above.

A host older than this never calls `ConfigureConfigTests`, and a module built before it compiles without it (a default
member, so `ModuleContract.Version` stays 2). The new types are in `BarakoCMS.Abstractions`.

#### Data step kinds

A module adds a kind of data step to solution packages (see [docs/solution-packages.md](docs/solution-packages.md)), for a
change to the entries of a tenant that core's own kinds (`renameField`, `setDefault`, `splitField`, `convert`) do not
make. A package that names the kind in its `dataSteps` runs it when a tenant upgrades to that version.

```csharp
public void ConfigureDataSteps(IModuleDataSteps steps)
{
    steps.AddKind("Shop.normalizePhone", new NormalizePhone());
}

internal sealed class NormalizePhone : IDataStepKind
{
    public IReadOnlyList<string> Validate(IReadOnlyList<string> fields, JsonElement with) =>
        with.TryGetProperty("digits", out var n) && n.TryGetInt32(out _) ? [] : ["digits is required, and is a number."];

    public IReadOnlyDictionary<string, object>? Rewrite(IReadOnlyDictionary<string, object> entry, IReadOnlyList<string> fields, JsonElement with)
    {
        var digits = with.GetProperty("digits").GetInt32();
        var answer = new Dictionary<string, object>();
        foreach (var field in fields)
        {
            var text = entry.FirstOrDefault(e => string.Equals(e.Key, field, StringComparison.OrdinalIgnoreCase)).Value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                _ => null,
            };
            var kept = text is null ? null : new string([.. text.Where(char.IsAsciiDigit).Take(digits)]);
            if (kept is not null && kept != text)
            {
                answer[field] = kept;
            }
        }

        return answer.Count == 0 ? null : answer;
    }
}
```

A package then writes `{ "id": "phone-digits", "kind": "Shop.normalizePhone", "type": "customer", "fields": ["Phone"], "with": { "digits": 10 } }`.

- **Names.** A key starts with the module's `Name` and a dot, has a name after the dot, and is at most 128 characters with
  no control character. It may not be one core has (`renameField`, `setDefault`, `splitField`, `convert`) or one a module
  added before. Any of these stops the host at startup with an error that names the module and the key. A package that
  names a kind no module on the server added is refused with a 400 that names the step and the kind.
- **What a step has.** `fields` is 1 to 10 names of single value Public fields of the type (the plan counts what the step would change, so a
  field that is Hidden or sensitive in the file, the installed file or the tenant's type is refused), none a token, a computed field or a
  rollup, none named by a rule, a header or a rollup, and `with` is an optional JSON object of at most 4000 characters once written as compact JSON.
  Core checks all of that itself, as it does for a rename.
- **Validate.** Called when the file is planned or installed, with no tenant, no network and no clock. Return one sentence
  for each problem (at most 5 are kept, each cut to 300 characters and cleaned of credentials). The sentence comes back with
  the step id in front of it.
- **Rewrite.** Called for each entry of the step's type, first to count what the step would change and then inside the
  upgrade's transaction to change it. It gets a copy of the entry's values of the fields the step names and no others (a text may be a `string` or a `JsonElement`),
  the names of the fields as the type spells them, and `with`. It answers the values to set, or `null` when the entry
  needs nothing. Core writes a value only for a field the step names, and only a string, a number or a boolean that the
  field's type accepts, in 1000 characters at most (a choice takes one of its options). Anything else fails the
  upgrade with a sentence that names the step and holds no value. The same instance serves every upgrade of every tenant,
  possibly at once, so keep no state in it. `Rewrite` is called again for an entry it already rewrote (a plan counts, a
  retry runs again), so answer `null` for data that is already in its final shape: running the step over what it wrote
  finds nothing to change.
- **Counts and bounds.** A step is counted in the plan by running `Rewrite` over the entries of the type, and counted
  again in the install's transaction under the type's locks. Counts that are not the plan's answer 409 and say to plan
  again, as for any step. The steps of one upgrade read at most 5000 entries between them and run for at most 30 seconds,
  checked between entries, so a kind does no input or output and does not wait: core cannot stop a call that does not
  return, and it holds the type's lock while it runs. A step that names a field an earlier step of the same type names is
  refused.
- **When a kind fails.** An exception from `Validate` or `Rewrite` fails the plan or the upgrade with a sentence core wrote
  ("the module's code ended with an error, and its text is not shown"). The exception's text is not in the answer, the audit
  entry or the log, and the log line names the exception type and the kind only. The upgrade is rolled back whole: the
  configuration, the entries other steps wrote, the record and the audit entry.
- **No services.** A kind is an instance the module makes. It is handed no session, store, tenant or service provider, so
  it cannot read or write anything but the entry it is given.

A host older than this never calls `ConfigureDataSteps`, and a module built before it compiles without it (a default
member, so `ModuleContract.Version` stays 2). The new types, `IModuleDataSteps` and `IDataStepKind`, are in
`BarakoCMS.Abstractions`.

#### Sensitive actions

Mark an endpoint that should need a fresh authenticator code, such as voiding a receipt:

```csharp
public override void Configure()
{
    Post("/api/billing/receipts/{id}/void");
    Definition.RequireCapability("void_receipts");
    Definition.RequireStepUp();
}
```

Without a valid `X-Step-Up` header the call gets 403 with `X-Step-Up-Required: true`. The CORS policy exposes `X-Step-Up-Required`, so a browser client can read it. The client asks for a code, posts it to `POST /api/auth/mfa/step-up`, and retries with the returned token, which lasts `Auth:StepUp:Seconds` (default 300). The setting is clamped to 30 to 3600 seconds, and a non-numeric value falls back to 300. The user must have MFA turned on. Stations and API keys can never pass a step-up endpoint, and get 403 without the retry header. The token is not tied to a tenant or a session, and stays valid until it expires even if the user turns MFA off. A TOTP already used at sign-in is refused until the next 30 second step, so have the client ask for a fresh code rather than reuse the one just typed.

A role with `RequireMfa` makes MFA mandatory for everyone holding it. Until they enroll, their token reaches only the MFA setup endpoints, and other calls get 403 with `X-Mfa-Enrollment-Required: true`. An endpoint that must stay reachable during enrollment calls `Definition.AllowDuringMfaEnrollment()`.

### Migrations

`CreateOnly` creates your tables on a database that does not have them and never alters them
afterwards. When a later version of your module adds an index or a column to a table it already
shipped, or has to rewrite stored documents, ship a SQL file for it. The host's `db-migrate`
command runs it once per database and records it in a ledger under your module's `Name`.
[docs/migrations.md](docs/migrations.md) is the operator's side of this.

Embed the files in your module's assembly under the name `barako-migrations/<version>/<name>.sql`:

```xml
<ItemGroup>
  <EmbeddedResource Include="Migrations\**\*.sql"
                    LogicalName="barako-migrations/%(RecursiveDir)%(Filename)%(Extension)" />
</ItemGroup>
```

with the files at `Migrations/<major.minor.patch>/<name>.sql` in your project. Nothing is
registered in code: the host reads the resources of each enabled module's own assembly and of its
`SchemaAssemblies`. The version is a folder for ordering your own files, by version and then by
name. Core's files always run before any module's.

Rules the host holds you to:

- The owner is your module's `Name`, taken from the assembly the file is in. A module named `core`
  cannot ship migrations, and two enabled modules cannot ship them from the same assembly; both
  stop the command with a message.
- A file that has been released is not edited. The ledger stores its checksum, and a run refuses to
  do anything while a recorded file differs from the shipped one.
- A file runs in a transaction with its ledger row. Write plain SQL, with no `BEGIN` or `COMMIT`.
- Say what happens where the change is already in place: either the skip query below, or a
  `-- barako:rerunnable` line if running the file twice changes nothing.
- Add `-- barako:skip-when: <query returning one boolean>` when the file must not run where its
  change is already in place. The query is asked again after the file has run and has to answer
  true then, or the file is failed and not recorded. Your table does not exist yet on a database your module is new to,
  and the first start creates it current, so a file that alters the table should skip when the
  table is missing as well:

  ```sql
  -- barako:skip-when: select to_regclass('public.mt_doc_things') is null or to_regclass('public.mt_doc_things_idx_label') is not null
  ```

- Add `-- barako:no-transaction` to a file that builds an index `CONCURRENTLY`. Keep it to one
  statement. It needs a skip query or a `rerunnable` line too, and is refused without one.
- Do not put a rollback in that folder. `db-migrate` runs every embedded file as a forward
  migration. Ship rollbacks outside the embedded set.

The module is trusted code and so are its files: they run with the application's database role.

### Seeding

`SeedAsync` runs in your own scope, your own session and your own transaction. The host commits it
once your seed returns.

- **Do not call `SaveChangesAsync` yourself.** Committing early gives up the all-or-nothing property
  your seed relies on.
- **You cannot see another module's seed data**, committed or not, and it cannot see yours. If your
  module needs data another module seeds, `DependsOn` will run that module first, but the sessions are
  isolated so you still cannot read what it wrote. `DependsOn` orders execution; it does not share data.
- **Throwing fails your seed and nobody else's.** It is logged against your module name; the other
  seeders still run and their committed work stays intact. Once every module has had its turn,
  failures are thrown together as an `AggregateException`, failing startup unless the host catches it.
- **Seeds must be idempotent.** They run on every start.
- **Declare who starts with your capabilities once, by seeded role id.** Hold a
  `CapabilityDefaults` beside your capability names and grant from it:

  ```csharp
  internal static readonly CapabilityDefaults Defaults =
      CapabilityDefaults.For(ReadNotes).GrantedTo(SystemRoles.Admin);

  public Task SeedAsync(IModuleSeedContext context, CancellationToken ct) =>
      Defaults.GrantAsync(context, ct);
  ```

  `SystemRoles.Admin` is the seeded Admin role: its fixed id, with its seeded name beside it. The
  grant finds the role by id, so a renamed Admin keeps your defaults, and falls back to the name
  where no role holds the id. A role that does not exist is skipped, never created. It only adds:
  a capability an operator gave a role stays, and one they took off a seeded role comes back on
  the next start. For a role your own module seeds, pass `new SeededRole(id, name)`. A gate that
  still honours role names under `Auth:LegacyRoleFallback` takes them from the same declaration:
  `Definition.RequireCapability(ReadNotes, Defaults.LegacyRoles)`. `ModuleCapabilities.GrantAsync`,
  which took role names and a session, is removed in 6.0, and so is the static `LegacyRoles` field
  the first-party capability classes carried. Build the list with
  `SystemRoles.LegacyNames(SystemRoles.Admin)`.
- **A content type you seed needs rights declared too.** Seeding a type gives no role any right on
  it, and only SuperAdmin passes a content check without a rule. Override `ContentPermissions`
  (a default member, so existing modules compile) and the host grants them right after your
  `SeedAsync`, in the same session:

  ```csharp
  public ContentPermissionDefaults? ContentPermissions => ContentPermissionDefaults.None()
      .Allow(NoteTypes.Note, SystemRoles.Admin, ContentAction.Create, ContentAction.Read);
  ```

  A role is named by seeded id and name, as in `CapabilityDefaults`, and one that does not exist
  is skipped. Where no role holds the id, a pre-existing role of the seeded name in the default tenant is granted. Only the deployment's role is matched, never another tenant's role of the same name.
  The grant seeds an entry only for a role that has none for that exact slug, and skips (with a warning) a slug no content type has, so a restart is not a
  write and rights an admin changed are never overwritten, including ones they switched off. The
  rules carry no conditions or field limits. A module that declares nothing grants nothing.
- **A capability your handler checks itself needs declaring.** `GET /api/capabilities` and the
  role write check read the vocabulary off the routing table. A name no route requires outright
  (BarakoCMS.Files asks for `manage_all_files` only when the file is somebody else's) is put there
  with `Definition.ChecksCapability(name)`, which gates nothing.

Modules previously shared one session committed once at the end, so one failure discarded every
module's work and any module could read another's uncommitted data.

### Middleware

`ConfigureApp(IApplicationBuilder app)` adds middleware to the request pipeline. `UseBarakoCMS`
calls it once per enabled module, and whatever a module adds runs at one fixed position. In order,
a request passes through:

1. Exception handling, forwarded headers, HTTPS redirection and HSTS outside Development, the
   security headers, the API contract header and the metrics scrape guard.
2. Core's rate limiter.
3. The correlation id and request logging.
4. Tenant resolution.
5. CORS.
6. Authentication, the token revocation check and the tenant access check.
7. `UseAuthorization`.
8. The rate limits that need a verified caller: the quota per API key (`RateLimiting:ApiKey`) and
   the named policies partitioned by `User` or `ApiKey`. With neither configured this step does
   nothing.
9. **Module middleware**, one module after another.
10. Core's output cache.
11. What answers: the health probes, the OpenAPI document and the endpoints. An endpoint's global
    pre-processors, the capability gate among them, run inside the endpoint.

What your middleware can rely on there:

- **The tenant is resolved.** Read it from the request's services:
  `context.RequestServices.GetRequiredService<TenantContext>().Slug`.
- **The caller is known.** `HttpContext.User` is the authenticated caller, or anonymous on an
  endpoint that allows it. A request with no token on an endpoint that needs one never reaches
  your middleware, and the token revocation check and the tenant access check have already run.
- **The request is within every core rate limit.** The limiter in step 2 and the one in step 8 have
  both let it through, so a request over an API key's quota, or over a named policy counted per
  user or per key, is answered 429 and never reaches your middleware.
- **The endpoint is matched and has not run.** `context.GetEndpoint()` returns it on a host built on
  `WebApplication`, which is how every barakoCMS host is built.

What it cannot rely on:

- **The endpoint's own checks have not happened.** The capability gate, the API key scope check,
  the idempotency filter and a host's device check are global
  pre-processors. They run inside the endpoint, after you. A request that reaches your middleware can still be answered 403, so
  middleware that answers without calling `next` (a cache, say) has skipped all of them and owns
  them.
- **There may be no endpoint.** A request for a path nothing is mapped to reaches your middleware
  too, anonymous or not, with `context.GetEndpoint()` null, before core answers it 404.
- **What you write before `next` on a cached route is not yours for long.** Your middleware is
  outside core's output cache, so it runs on every request, including one the cache answers. A
  response header written before `next` is stored with the cached response and replayed to every
  later caller over whatever you wrote for that request. Write response headers in
  `context.Response.OnStarting`, as the example above does and as core does for its own: that value
  is the current request's on a cached response too. And a `Set-Cookie` written before `next` stops
  core storing the response at all, which switches the cache off for that route.
- **It does not see the health probes.** Requests under `/health` go around module middleware, the
  same way they go around core's output cache, so a module that throttles or caches cannot decide
  whether a pod is restarted.

**What you are handed.** `app` is a branch of the pipeline that belongs to your module, made with
`IApplicationBuilder.New()`, not the host application. It shares the host's container
(`app.ApplicationServices`). It is not a `WebApplication` and not an `IEndpointRouteBuilder`, and it
does not carry the host's route builder, so `UseEndpoints` on it cannot map onto the host: a
module's endpoints ship in `EndpointAssemblies`. Everything you add to it lands at step 8 and
nowhere else, so a module cannot put middleware ahead of tenant resolution or authentication, and
cannot reorder or remove what core added.

What that does not prevent: a module can end a request by not calling `next`, which is what a
throttle or a cache is for, and it can answer a path of its own from inside its branch, by hand or
with its own `UseRouting` and `UseEndpoints`, for a request core matched to no endpoint. Anything
served that way has none of the endpoint checks listed above. Like the scoped configuration
section, this is a boundary and not a sandbox.

**Order between modules.** The order modules are configured in: `DependsOn` first, then
registration order (what the callback added, then what discovery found, by type name). The first
module is outermost, so it sees a request before the next module does and the response after it.

**Order between hooks.** `ConfigureServices`, then `ConfigureSchema`, then `ConfigureApp`, then
`SeedAsync`. `UseBarakoCMS` builds the Marten store before it calls any `ConfigureApp`, so a module
whose schema is refused fails under its own name before any pipeline hook runs.

**A hook that throws** stops startup. `UseBarakoCMS` throws an `InvalidOperationException` naming
the module, with the module's exception inside it, and every module's hook runs before any module
middleware is added, so a failure leaves none behind. Middleware that cannot be constructed fails
the same way, by name, when the pipeline is built.

**Keep it to adding middleware.** The hook runs on every start of the host, including a start that
only runs a `db-assert`, `db-apply` or `db-patch` command, so it is not the place for work that
needs the database or the network.

**A module left off `BarakoCMS:Modules:Enabled`** does not have the hook called.

**The position is part of the contract.** Moving it would change what every module's middleware can
see, so it moves `ModuleContract.Version`.

`ModuleConfigureAppTests` holds the position over HTTP, on both sides, with the output cache
behaviour and the order of the hooks. `ModuleAppPipelineTests` holds the ordering between modules,
the branch, the health probe exemption and the failure behaviour.

### Configuration

A module receives its own `Modules:{Name}` section, never the application root.

```json
{
  "Modules": {
    "MyFeature": { "ApiKey": "...", "Enabled": true }
  }
}
```

As an environment variable that is `Modules__MyFeature__ApiKey`.

This is deliberate. The root also holds `ConnectionStrings`, `JWT` and `InitialAdmin`, and no module
needs the database password or the token signing key. Handing them to every referenced package was
authority granted by accident rather than on purpose.

It is a boundary, not a sandbox. In-process code can read the environment directly whatever the host
passes it. What the scoping buys is that a module wanting a core secret has to reach around the API
to get it, which is a signal, and something a reviewer can grep for. A module is trusted code; the
trust decision is made when someone references the package.

**Moving an existing module.** If your module read a root-level section before this change, set
`LegacyConfigurationSection` to it. When `Modules:{Name}` is empty and the legacy section is not, the
host passes the legacy one and logs a warning naming both keys, so upgrading does not silently
un-configure a working deployment:

```csharp
public string? LegacyConfigurationSection => "Sample";
```

Remove it once deployments have moved. It will stop being read in a future major version.

A half-finished migration works: if some keys have moved and some have not, both sections are read
and the scoped value wins where both define the same key. Moving one key at a time is safe.

**Showing configuration to an admin.** `GET /api/modules/{name}/configuration` lists the keys a module
runs with and where each value came from (`appsettings`, `environment`, `default`, or `unknown` for a
provider it cannot name). It shows nothing a module has not listed. Declare the keys that are safe to
read, never the ones that are not, with `ConfigurationView`:

```csharp
public ModuleConfigurationView? ConfigurationView => new(
[
    new("Host"),                                  // deployment scope, the default
    new("Port"),
    new("From", ConfigurationScope.Tenant),       // a tenant administrator may read it too
]);
```

- The default is `null`: the route answers 200 with an empty list, never every key.
- A key covers what is beneath it, so `new("Relay")` lists `Relay:Host` and `Relay:Port`.
- A key you did not list is reported as present with its value redacted, to a platform
  administrator only.
- A listed key is still redacted when its name reads as a credential (`Password`, `ApiKey`,
  `ConnectionString`, anything with `secret`, `token` or `auth` in it) or its value holds one
  (`smtp://user:pass@host`, `password=...`, a token). Listing a key by mistake does not leak it.
  The rules are `barakoCMS.Core.CredentialRedaction`. A short secret under an innocent name is shown
  if the module lists it, so the module's listing is the control: list only keys that are safe to read.
- Scope is `Deployment` unless you say `Tenant`. The route needs `view_module_configuration`, which
  only SuperAdmin holds by default. A caller who holds it through a tenant role sees tenant scope keys
  and nothing else; deployment scope keys are left out of their answer.
- The section is `Modules:{Name}` unless `ModuleConfigurationView.Section` says otherwise. A
  `default` source means no provider holds the key, so the default in your code applies; the route
  does not know that value.
- Adding the member does not move `ModuleContract.Version`. The response is never cached.

Under the hood `AddBarakoCMS` collects the modules and:

- calls each `ConfigureServices`,
- adds each module's `EndpointAssemblies` to FastEndpoints discovery (additive to the host scan),
- registers each module as a singleton `IBarakoModule` so `RunBarakoModuleSeedersAsync` can seed it.

The Marten store is built on first use, and building it:

- calls each `ConfigureSchema` with an `IModuleSchema` restricted to the module's own document types.

`UseBarakoCMS` builds the store first, if nothing has yet, and then calls each `ConfigureApp`, in
the same module order, at the position described under [Middleware](#middleware).

Default services (e.g. the mock `IEmailService`) are registered with `TryAdd`, so a module can
substitute a real implementation.

`IFileStore` is how the core, or a module that must not reference BarakoCMS.Files, stores, reads
and deletes a file in the scope's tenant. BarakoCMS.Files implements it. No member takes a tenant:
the scope decides it.

- `FindPublicAsync`, `OpenPublicAsync` and `PublicUrlAsync` take no caller and hand out public
  files only. A private file reads as absent. These are the members for work with no user, such as
  a workflow.
- `FindAsync` and `OpenAsync` take the signed-in user as a `ClaimsPrincipal` and give that user
  what the two download routes would: any public file, and a private one only to the user it
  belongs to or to a user holding `manage_all_files` (Admin and SuperAdmin by default), read from
  that user's stored roles in the scope's tenant. A principal that is not signed in,
  comes from an API key, or carries a `tenant` claim for another tenant gets public files only.
  Pass the principal of the current request. The store does not check again that its token is
  still valid, that its tenant is still active, or device trust; the request pipeline did.
- `SaveAsync` stores a file after the checks an upload gets (allowed type, content matching the
  type, 10 MB, and the virus scan when one is configured) and answers with the file or the reason
  it was refused. It checks nobody's right to store: the module calling it gates its own route.
  `Owner` is the user the file belongs to, and may be left empty. `SuppliedBy` is the user who
  sent the file, named as the actor in the audit entry a scanner refusal leaves; leave it null
  for a file a job produced.
- `DeleteAsync` deletes for a caller who could delete through `DELETE /api/files/{id}`: one
  holding `upload_files` who is the file's owner or holds `manage_all_files`. It answers `InUse` while an
  entry names the file, unless forced.
- `FindPublicManyAsync` and `FindManyAsync` answer what `FindPublicAsync` and `FindAsync` would for
  each of many ids, keyed by id. BarakoCMS.Files reads them all in one query, so the caller bounds
  how many it asks for. A store that does not implement them is asked once per id. The core's
  [file fields](docs/file-fields.md) read through these, 500 ids at a time.
- `EraseAllAsync` removes a batch of the scope's tenant's files, resizes included, with the bytes
  behind each, in id order and skipping the ids passed in. It answers how many records it removed
  and the ids it could not remove, whose records are kept. It is for a tenant erase and checks no
  caller. `CanEraseAll` says whether a store implements it, so the erase can ask first. The bytes go
  before the record.
- `StoredFileInfo` carries `PublicUrl` (what `PublicUrlAsync` would answer, null for a private
  file), `Alt` and `Caption` beside the name, type and size.

`SaveAsync` and `DeleteAsync` commit through the scope's session, which the storage shares. Call
them before staging anything else on that session: with work already staged they throw
`InvalidOperationException` and do nothing, so a refused or failed save never commits a caller's
rows. A save stores the bytes and then the record, in two commits, so a crash between them leaves
bytes no record names, as on upload.

Inside a content batch (`IContentBatchRunner`) the session writes into the batch's transaction and
does not commit it. With the Postgres storage a file saved or deleted there is committed or rolled
back with the batch. With an object store the bytes are written or removed at once: a batch that
rolls back after a save leaves bytes no record names, and one that rolls back after a delete
leaves a record whose bytes are gone. Do not delete through the seam inside a batch on an object
store.

With no module that stores files the default throws on every call, naming the module to enable. Every member except `FindPublicAsync`, `OpenPublicAsync` and `CanEraseAll` has a
default that throws `NotSupportedException`, so a store written against those two still compiles.

### Routes for read-only API keys

A read-only key (`bcms_ro_`) refuses every write and reads a short allowlist. A module can open its
own route to such a key with one of two markers in `BarakoCMS.Abstractions` (namespace
`barakoCMS.Modules`), set on the endpoint definition in `Configure()`:

```csharp
Definition.AllowReadOnlyKeySelf();   // a self-service route
Definition.AllowReadOnlyKeyRead();   // a read route that is a POST only to carry a body
```

- `AllowReadOnlyKeySelf` lets any API key bound to a service principal call the route with any
  method, read-only or not, when the key names no content types. It skips the key's scope check,
  `cap:` scopes included. A read-only key with no principal is refused as on any unmarked route. The
  endpoint must filter every read and write by `User.TryGetOwnerId(out var ownerId)` and by the
  tenant. `TryGetOwnerId` gives the principal id, gives a full key with no principal its creator's
  user id, and fails for a read-only key with no principal, which the endpoint answers with 403. Core
  cannot check that you did.
- `AllowReadOnlyKeyRead` lets an API key through whatever the method, read-only or not, with its
  scopes and content type limits applied as for a GET. Use it only for a route that changes nothing.

Both markers apply to full keys too, so a read-only key is never more capable than a full one on a
marked route. Core registers neither marker on any route. **Marking a route widens what the API keys
the marker covers can do on the instance** (for a self route, the principal-bound keys), and the
administrator who enabled your module chose that, so say it in your README.

A named rate-limit policy partitioned by `User` reads the `UserId` claim, which a principal key does
not carry, so every principal key would share one bucket. Partition a self route by API key. A revoked, expired or disabled-principal key never reaches the route. Adding the markers does
not move `ModuleContract.Version`: no member of `IBarakoModule` changed. Your own routes still carry
your `HttpContractVersion`.

### Durable work

**No host implements this yet.** The interfaces below are in `BarakoCMS.Abstractions` so they can be
reviewed as a contract first. The host registers nothing for them, so resolving one fails until the
implementation lands (#965). What follows is what the interfaces' own documentation promises, and
what an in-memory fake in this repository's tests keeps.

- `IDurableOutbox` queues a message, now (`EnqueueAsync`) or no earlier than a time
  (`ScheduleAsync`). Both return the message's id.
- `IDurableRuns` starts a run once per id (`StartAsync`), parks it until a key is resumed or a
  deadline passes (`WaitAsync`), and resumes it (`ResumeAsync`). Each answers false when its key
  cannot be used, and stages nothing then.
- `IDurableMessageHandler<TMessage>` handles one message type. It is a plain class registered in
  `ConfigureServices`, and it is given the message, the tenant and the message's id.

The rules a module writes against:

- **Staged, not sent.** Every call stages into the session the caller is writing with and commits
  with that session's save, or not at all. Save afterwards.
- **The tenant is the session's.** No call takes a tenant. The handler runs in the tenant the
  message was queued in and is told which.
- **Attempted at least once.** A message can reach its handler more than once, so a handler is
  idempotent on `DurableMessageContext.MessageId`. No order is promised between two messages.
- **A throw is a failed attempt.** It is retried later and, when the attempts run out, kept as a
  dead letter. A handler that knows a failure is permanent records it and returns.
- **A unit of work that loses a key to another fails to commit** with
  `DurableWorkConflictException`, and nothing in it is committed.
- **A message is stored data.** It is written as JSON under its type's name, so a renamed type
  strands what is already stored. It must not carry a credential.
- **Keys start with the module's name** (`forms:reply:...`), because run ids and wait keys share
  one namespace per tenant with every other module.

## Writing a module outside this repository

Everything above applies. This section is what a module that ships as its own package needs on top.

### Start from the template

```sh
dotnet new install BarakoCMS.Templates
dotnet new barakocms-module -n Acme.Notes
cd Acme.Notes
dotnet test
```

`-n Acme.Notes` gives a module named `Notes` in the `Acme.Notes` package: an `IBarakoModule` that
declares `ContractVersion`, binds its options from `Modules:Notes`, seeds one content type and
grants its capabilities to Admin at seed; two endpoints, `GET /api/notes/notes` (paged and tenant
scoped) and `POST /api/notes/notes`, each gated on a capability; a `list` screen and a `form`
screen over them (see Console screens above), with `ConsoleRoutePrefix` set to `/api/notes`; a
README in the structure below; an icon placeholder; a `Directory.Build.props` carrying the
packaging metadata and the `barakocms-module` tag; and a test project on `BarakoCMS.Testing` with
five tests. The tests need Docker. `--BarakoCMSVersion` and
`--TestingVersion` pin the packages the module builds against; the defaults are the versions the
template shipped beside.

### Writing content from your own route

A route that creates content as the caller calls `IContentCreator.CreateAuthorizedAsync(permissions, contentType, data, HttpContext, ct)`.
It does what `POST /api/contents` does for one entry, and answers in the same order: loads the caller, refuses undefined input, asks whether their role may create the type, refuses a type whose line type no longer points back at it, drops fields they may not write, validates, runs the type's hooks, applies the caller's create rule to the entry as it will be stored (on the branch it is written to), checks line totals, and commits the request's own session. That commit includes anything the route staged in the session before the call, so stage nothing you would not store with the entry. Call it inside a request, with the `IContentCreator` injected into the route: a creator from another scope, a null `HttpContext` or one with no `RequestServices` throws `InvalidOperationException`. Any answer but `Created`, or an exception, leaves nothing pending in the session: the entry and anything the route staged before the call are dropped, so the call is all or nothing. The route does not save. Handle every `AuthorizedCreateStatus` and save nothing after any but `Created`: `Created` 200 with the id, `Unauthorized` 401, `Forbidden` 403 (no detail), `RuleRefused` 422 (with the rule's message), `Invalid` 400 (with the errors), `Conflict` 409 (a client-allocated number another request took first). A null or blank `contentType` throws. Calling `CheckAsync` and `StageAsync` yourself skips steps and is the way a route ends up around a type's permissions. The template's `POST /api/<name>/notes` is the example, and it answers 200 with the new id, as `POST /api/contents` does.

### Test it on a real host

`BarakoCMS.Testing` holds `BarakoTestHost`: the real host pipeline over a PostgreSQL that
Testcontainers starts, with the modules you name registered and discovery off, the system roles
and the initial admin seeded, and every module's seeder run. Derive a fixture that names your
module, then take it as an xunit class fixture:

```csharp
public sealed class NotesHost : BarakoTestHost
{
    public NotesHost() : base(o =>
    {
        o.Modules.Add(new NotesModule());
        o.Settings["Modules:Notes:Greeting"] = "test";
    }) { }
}

public class NotesModuleTests : IClassFixture<NotesHost>
{
    private readonly NotesHost _host;
    public NotesModuleTests(NotesHost host) => _host = host;

    [Fact]
    public async Task An_Admin_reaches_the_endpoint()
    {
        var client = await _host.CreateClientAsync("Admin");   // only what the seeders granted Admin
        var response = await client.GetAsync("/api/notes/notes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
```

`CreateAdminClientAsync()` signs in as the seeded admin, who is also SuperAdmin and so passes every
gate; `CreateClientAsync("Admin")` is the one that proves your seeder granted the capability.
`CreateTenantAsync()` and `CreateAdminClientAsync(slug)` cover a second tenant, `OpenSession()` is a
Marten session for arranging data, and `CreateClient()` is anonymous. Nothing is faked: a module
that fails the contract check or configures a document type it does not own fails here the way it
fails on a deployment.

#### More than one host in a test process

FastEndpoints keeps some of its state in statics, one copy for the whole process: the JWT signing
key, its endpoint configuration, and the service resolver that code outside a request resolves
through. Each host that starts writes its own values there. `BarakoTestHost` copes with the first
two for you: each host validates tokens with its own key, and hosts in one process start one at a
time, so several fixtures can run side by side.

The resolver it cannot fix. After a host is disposed the static still points at that host's
disposed services until another host starts, and anything that goes through it outside a request
then throws `ObjectDisposedException`. `JwtBearer.CreateToken` is one: the core issues every token
with it. So:

- Copy the fixture pattern above. One host per fixture, shared by the class and disposed by xunit
  when the class is done, is safe.
- Do not build and dispose a host inside a test while another host in the same process is still in
  use. If a test has to, give it its own collection with `DisableParallelization = true`, and do not
  issue tokens or send FastEndpoints commands outside a request after it.
- Sign tokens for a test with `CreateAdminClientAsync`, `CreateClientAsync` or `JwtKey`, not with
  `JwtBearer.CreateToken` from the test itself.

barakoCMS's own suite builds such hosts in `JobWorkerSchemaOrderTests`. It puts the resolver back
after each one with a test-only helper, `BarakoCMS.Tests/FastEndpointsResolver.cs`, which reaches
into FastEndpoints internals; it is a workaround for this repository, not an API to depend on.

### What the host checks at startup, and what it does not

Checked, in this order, before any request is served:

1. **The contract version.** A module stating a `ContractVersion` outside
   `ModuleContract.MinimumSupported` through `ModuleContract.Version` is refused by name, and one
   older than the minimum is told which members were removed. Unstated (`0`) is accepted. Only
   enabled modules are checked.
2. **Registration.** The same module class added twice is refused, and so are two modules sharing a
   `Name`.
3. **Ordering.** A `DependsOn` naming a module that is not registered is refused by name; a cycle is
   refused with the cycle printed.
4. **The enabled list.** A name in `BarakoCMS:Modules:Enabled` that matches no module refuses
   startup and lists the names available.
5. **Schema ownership.** `ConfigureSchema` throws on a document type from an assembly the module
   did not declare in `SchemaAssemblies`.
6. **The pipeline hook.** A module that throws in `ConfigureApp` stops `UseBarakoCMS` with an error
   naming it.
7. **Seeding.** Each seeder runs in its own session and transaction; one throwing is logged against
   the module and does not stop the others. After all seeders run, any failures are thrown together
   as an `AggregateException`, failing startup unless the host catches it.

Not checked, and worth knowing:

- **The core version you compiled against.** The contract version is about `IBarakoModule`, not
  about the `BarakoCMS` package. Whether your module binds against the core it is loaded into is
  NuGet's question, answered by the dependency range in your `.csproj`. A module compiled against
  core 3.21 and loaded into a 5.0 that renamed a type you used fails at the first call, not at
  startup.
- **What your services and endpoints do.** The host registers what `ConfigureServices` adds and
  serves what your assembly declares. It does not inspect either.
- **The capabilities you seed.** A capability name is a string; nothing validates it. Your
  endpoints ask for it and your seeder grants it, and the two agreeing is your test's job.
- **Schema changes to existing tables.** Production runs `CreateOnly`. See the known limitation
  under "Choosing which modules run".

### Sending from a module while a config test runs

A test of a configured system runs in a scratch tenant, and nothing a scratch scope does may leave the
process. At the end of `AddBarakoCMS` core wraps the last registration of `IEmailService`, `ISmsService`,
`IConnectorSender`, `IConnectorFetcher` and `IFileStore`. In a scratch scope they resolve to an
implementation that records what it was asked to send. In any other scope they resolve to your
registration as it was, with the same lifetime.

- Register a seam as scoped, as the Smtp and Files modules do (core registers its own defaults and the connector
  sender and fetcher as scoped too). A singleton, or an instance, cannot see the scope it is asked from, so it is
  not wrapped: a scratch scope would reach it. Nothing throws, the host logs a warning at start that names the
  seam, and a test run is not started on that host until the seam is fixed. The run is refused with a reason that
  names each seam.
- A registration made by the host after `AddBarakoCMS` wins, and is not wrapped either. The same warning and the
  same refusal name it.
- A transient seam, such as a typed `HttpClient` registration, is wrapped like a scoped one. Asked of the root
  provider, which is never a scratch scope, or taken by a singleton, it resolves to your registration as it did
  before. A singleton that took a seam this way keeps it for good, so it is outside what a test run captures.
- Every client the HTTP factory builds is covered: a named client, a typed client and `CreateClient()` with no
  name, whichever module registered it. Core adds a handler in front of all of them, with
  `ConfigureHttpClientDefaults`. For a call that belongs to a scratch run it records the method, the host, the
  path, the names of the query parameters (never their values, which is where a key or a token goes, and a
  parameter written with no `=` is recorded as `(no value)`), the headers
  that are not credentials and the start of the body as an item of kind `request`, never the user info of the
  address, answers 200
  with an empty body, and never calls the handlers behind it, so no name is looked up and nothing connects. Any
  other call goes through unchanged. Do not register a default handler of your own before `AddBarakoCMS` that
  stands in front of it: the check reads the handler chain of every client name, and a scratch run is refused,
  with the client named, when core's handler is not first. Configure a client through its builder
  (`AddHttpClient(...).ConfigureHttpClient(...)`), not by writing `HttpClientFactoryOptions` directly: the check
  finds a client by the options the builder registers, and a client written only into the factory's options is not
  named by it.
- The handler knows a call belongs to a scratch run from the execution context, which the run arms and the
  workflow runner arms for each step and each failure handler of a scratch tenant. What a call does depends on
  the run its context names. With no run named, it goes through. While the run is live, it is captured, and so
  is a call from a timer or a loop created during the run, until the run ends. For 15 minutes after the run
  ended, a call that still carries the run's context is refused with an `InvalidOperationException` and is not
  sent, and the host logs one warning for the run. After that the call goes through, and the host logs one
  warning for the run that work created during a test run kept its context and is now treated as ordinary work.
  Work that does not flow the execution context (a thread started with `ExecutionContext.SuppressFlow`, a hosted
  service) has no context to read and is not captured. So an action that says `SafeInConfigTest` has to await
  everything it sends: work it starts and does not await can outlive the run and send for real once the 15
  minutes have passed.
- `new HttpClient()`, a socket and a vendor SDK are not covered. Take `IOutboundCapture`,
  and when `Active` is true call `Record` instead of sending. Record no credential and no API key. A run keeps
  at most `OutboundCaptureLimits.MaxItems` items and `OutboundCaptureLimits.MaxBytes` bytes of text, and
  `Truncated` says when something was cut. Every scope a run opens for its scratch tenant shares those items. The
  canned answers a case sets are bounded on their own, by `OutboundCaptureLimits.MaxResponses` and by the size
  of each body, and do not count against the bytes of the items.
- The email and SMS services of a host with no provider are core's defaults, which send nothing, and the actions
  that send fail a step on them. The capturing service in a scratch scope stands in for that default when it
  replaced it, so a step that fails in production fails in a test run.
- `IFileStore` in a scratch scope depends on the host. With no module that stores files, core's own store is
  left as it is, so every site that tests for it behaves as on the host. With a store, a scratch scope gets one
  that answers "not found" to every read (a scratch tenant holds no files), refuses every write with
  `InvalidOperationException` ("Files are not available in a test run."), and answers zero to `EraseAllAsync` so
  the clean up finishes. A refused write is still recorded as an item of kind `file`, with the name, the type and
  the size of the file.
- A real tenant's service is built by the container once, as before, and the scope disposes it. A scoped seam that
  is disposable is disposed twice at the end of the scope, and a transient one twice for each time it was resolved:
  the moved registration and the wrapper both track it. `Dispose` has to be safe to call again, as .NET asks.
  What you read from `IServiceCollection` after `AddBarakoCMS` for these five services is a factory, with a keyed
  copy of your registration beside it.

### Saying an action or a failure handler is safe in a config test

`IWorkflowAction.SafeInConfigTest` and `IWorkflowRunFailureHandler.SafeInConfigTest` are default interface
members that answer false. In a test run, which is a run in a scratch tenant, an action that answers false is not
run. Its step is recorded as skipped, with `SkippedInTest` true and a reason in `Error` that names the action's
`Type`, and the steps after it go on. A step skipped in a test counts as done, so the run can still end
Succeeded. A failure handler that answers false is not called, and core logs one line that names the handler type
and the run. A real tenant's steps and failures reach both whatever they answer, and nothing about a real
tenant's stored run changes. `SkippedInTest` is left out of a stored step when it is false. Adding the member
does not move `ModuleContract.Version`, as for `HonoursIdempotencyKey`.

Answer true only when everything the action or handler does stays behind what a test run captures: the email and
SMS services, the connector sender, the file store, an `HttpClient` from `IHttpClientFactory`, the database of its
own tenant, or `IOutboundCapture`. An action that opens a socket, builds its own `HttpClient`, calls a vendor SDK
or starts work it does not await leaves it false. A Conditional runs a child that answers false as a step that is
not run: the branch succeeds and its note names each child that was not run. A nested Conditional passes up
only what the gate did not run, so the note names it at every depth and a condition's own note stays where it was. A branch with a child that failed carries the same
list in the message of its failure.

The webhook action does not look a name up in a test run, since the lookup leaves the process. Everything the
address guard decides without a lookup still applies, so a webhook to an address in a blocked range, or to
`localhost` or a name under it, fails the step with the same message as in production. What an ordinary name
resolves to is not checked in a test run.

A compensation that answers false is not run either. It is stored as `NotDeclared` with `SkippedInTest` true and a
reason that starts with "Not run in a configuration test." in `Error`, and no status or enum member is new. The
action it would undo stays done, so the run's `Compensation` reads `Incomplete`, as it does in a real tenant for an
action that nothing undid. A test that expects a rollback sees it did not happen. `SkippedInTest` is left out of a
stored compensation when it is false, and the API does not serve it. A compensation that answers true runs in a
test run, and the run reads `Compensated` when it succeeds.

### A module is trusted code

Say it plainly: a module runs in the host's process, as the host's identity, with the host's
database connection. The scoped configuration section keeps core's secrets out of what the host
hands you, and it keeps nothing out of what in-process code can reach for. There is no sandbox, no
permission model and no isolation between modules beyond the schema ownership check and the
per-module seed session.

The trust decision is made when someone references your package, the same way it is made for any
other dependency. For a module author that means: read what you depend on, pin versions, and do not
reach past the contract into core's internals, because nothing stops you and the contract version
says nothing about what you find there.

### Publishing

**Name.** `BarakoCMS.*` is the first-party prefix; do not use it. `<Vendor>.BarakoCMS.<Feature>` or
`<Vendor>.<Feature>` both read well. `IBarakoModule.Name` is the short feature name (`Notes`, not
`Acme.Notes`), because it is the configuration section, the `Enabled` entry and the `DependsOn`
target, and none of those want a vendor in them.

**Tag.** Keep `barakocms-module` in `PackageTags`. One search on nuget.org returns every module that
carries it, first-party or not, and that is the whole listing. The template's `Directory.Build.props`
sets it; append your own tags after it.

**Version.** Your version is yours, semver over your own surface. Two things are versioned against
core and both belong in the README, not the version number: the `BarakoCMS` dependency range you
build against, and the contract version you declare. Widen the range when you have tested against a
newer core; bump your major when a core change forces you to break your own surface. Do not mirror
core's version, since a module that says 4.0 because core said 4.0 tells nobody what changed in it.

**README.** The template's is the house structure: one line on what it adds, how to enable it, the
configuration keys under `Modules:<Name>`, a table of endpoints with the capability each asks for,
and a compatibility line naming the contract version and the core range it was tested on. A package
with no README renders as an empty page on nuget.org, which is where people decide.

**Icon.** `assets/icon.png`, a real PNG under a megabyte, referenced from the props file. The
template ships a placeholder.

## First-party modules

| Package | What it adds |
|---|---|
| [BarakoCMS.Import](BarakoCMS.Import) | Bulk import: analyze `.xlsx`/CSV uploads and create content |
| [BarakoCMS.Files](BarakoCMS.Files) | File attachments (upload/download) stored in Postgres |
| [BarakoCMS.Email.Smtp](BarakoCMS.Email.Smtp) | SMTP email provider (`IEmailService`), inert until a host is configured |
| [BarakoCMS.Kubernetes](BarakoCMS.Kubernetes) | `GET /api/monitoring/k8s`: nodes and deployments of the cluster the API runs in, behind `view_monitoring`; brings the Kubernetes client with it. In neither published image: reference the package from your own host |
| [BarakoCMS.Pages](BarakoCMS.Pages) | Page tree over a content type: parent loop, depth and reserved slug rules, public navigation and path resolution, and an authenticated tree |
| [BarakoCMS.Files.S3](BarakoCMS.Files.S3) | S3-compatible storage for the Files module (AWS S3, Cloudflare R2, SeaweedFS); public files get a direct URL, private files are proxied |
| [BarakoCMS.ExternalAuth](BarakoCMS.ExternalAuth) | Sign-in with Google, GitHub, Facebook or LinkedIn over OAuth, matched to a user by verified email, and with any OpenID Connect provider configured by issuer URL |
| [BarakoCMS.FeatureFlags](BarakoCMS.FeatureFlags) | Feature flags, toggled and targeted by tenant, user or percentage, evaluated server side |
| [BarakoCMS.Portability](BarakoCMS.Portability) | Adds content entries to config export, plan and apply, so types and entries move as one JSON document |
| [BarakoCMS.Diagnostics](BarakoCMS.Diagnostics) | Client error log: browser errors posted to `/api/client-errors`, deduplicated by fingerprint |
| [BarakoCMS.AI](BarakoCMS.AI) | Semantic search over published, public content with an embedding model run by Ollama by default |

The core also ships passwordless **email OTP sign-in** (`POST /api/auth/otp/request` + `/verify`),
which uses whatever `IEmailService` is registered.
