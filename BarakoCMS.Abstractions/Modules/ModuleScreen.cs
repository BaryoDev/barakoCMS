namespace barakoCMS.Modules;

/// <summary>
/// A console screen a module asks for, described by a kind and its parameters. A module picks a
/// kind and fills it in. It does not describe positions, styling or components.
/// </summary>
/// <param name="Kind">One of <see cref="ModuleScreenKind"/>. Any other value drops the screen.</param>
/// <param name="Slug">
/// Lowercase letters, digits and hyphens, 1 to 40 characters, starting with a letter or digit.
/// Unique within the module.
/// </param>
/// <param name="Title">1 to 60 characters after trimming, no control or format characters.</param>
/// <param name="Capability">
/// The capability a caller must hold to see the screen: lowercase letters, digits and underscores,
/// starting with a letter, at most 60 characters. Required, so no screen is open to every caller
/// who can list modules. A screen is not access control: every route it names still checks its own
/// permission. See <see cref="ModuleScreen.DeploymentWide"/> for a module whose routes ask for the
/// capability through a global role only.
/// </param>
/// <remarks>
/// Core checks these rules when it builds the module list. A screen that breaks one is dropped and
/// a warning names the module, the slug and the reason. The module's other screens and cards still
/// show. At most 12 screens per module are kept. See <see cref="IBarakoModule.ConsoleScreens"/>.
///
/// Every <c>{name}</c> placeholder in an action path must be the name of one of the screen's fields.
/// The console fills it from the row's field of the same name, so the toggle action of a list of
/// flags can name <c>/api/feature-flags/admin/{key}/toggle</c> when the list has a <c>key</c> field.
/// A screen with a placeholder that names no field is dropped.
///
/// Per kind, what must be present:
/// <list type="bullet">
/// <item><c>list</c>: a source (<see cref="ContentType"/> or <see cref="Route"/>) and at least one field.</item>
/// <item><c>detail</c>: a source and at least one field.</item>
/// <item><c>form</c>: at least one field, and either a <see cref="ContentType"/> to save to or at least one action.</item>
/// <item>
/// <c>chart</c>: a <see cref="Route"/> that returns the series, a <see cref="ChartType"/> from
/// <see cref="ModuleScreenChartType"/>, an <see cref="XField"/> and at least one <see cref="Series"/> entry, all
/// named among the fields, each series field of a numeric type. A pie or a donut takes one series.
/// </item>
/// <item>
/// <c>table</c>: a <see cref="Route"/> that returns the rows and a <c>totals</c> object, at least one
/// field, and at least one <see cref="TotalsFields"/> entry naming a numeric field.
/// </item>
/// <item>
/// <c>stats</c>: a fixed <see cref="Route"/> that returns one JSON object of numbers keyed by field
/// name, at least one field, and 1 to 8 <see cref="Stats"/> entries, each naming a numeric field. It
/// takes no chart type, x field, series, totals fields or links, and may declare
/// <see cref="Parameters"/> and <see cref="Actions"/>.
/// </item>
/// </list>
/// The route computes every aggregate. The descriptor only says how to show them, and the console never
/// sums, groups or averages.
/// </remarks>
public sealed record ModuleScreen(string Kind, string Slug, string Title, string Capability)
{
    /// <summary>
    /// A content type the screen shows or saves to, through core's content routes. Optional. Set
    /// this or <see cref="Route"/> as the source, not both.
    /// </summary>
    public string? ContentType { get; init; }

    /// <summary>
    /// A GET path the module serves for the rows or the record, under <see cref="IBarakoModule.ConsoleRoutePrefix"/>.
    /// Optional. Set this or <see cref="ContentType"/> as the source, not both.
    /// </summary>
    public string? Route { get; init; }

    /// <summary>The fields shown or edited, at most 50. See <see cref="ModuleScreenField"/>.</summary>
    public IReadOnlyList<ModuleScreenField> Fields { get; init; } = [];

    /// <summary>What a person can do from the screen, at most 10. See <see cref="ModuleScreenAction"/>.</summary>
    public IReadOnlyList<ModuleScreenAction> Actions { get; init; } = [];

    /// <summary>Where the screen sits in the console's navigation: lower first, 0 or more. Ties keep declared order.</summary>
    public int Order { get; init; }

    /// <summary>
    /// True when the module's routes for this screen accept the capability only if the caller holds
    /// it through a global role, not through a membership in one tenant. Default false.
    /// </summary>
    /// <remarks>
    /// A module that stores one table for the whole deployment (as Feature Flags does) refuses a
    /// caller whose capability comes from a tenant membership, so a screen that showed for that caller
    /// would lead to a 403. With this set, <c>GET /api/modules</c> lists the screen only to a caller
    /// who holds <see cref="Capability"/> through a global role, the check those routes make.
    /// </remarks>
    public bool DeploymentWide { get; init; }

    /// <summary>
    /// For a <c>chart</c>: one of <see cref="ModuleScreenChartType"/>. Null for every other kind, and a
    /// screen of another kind that sets it is dropped.
    /// </summary>
    public string? ChartType { get; init; }

    /// <summary>
    /// For a <c>chart</c>: the name of the field on the x axis, or the label of each slice for a pie or
    /// donut. One of the screen's fields. The route returns the series as rows with this JSON property.
    /// </summary>
    public string? XField { get; init; }

    /// <summary>
    /// For a <c>chart</c>: what to plot on the y axis, one entry per series, at most 8. See <see cref="ModuleScreenSeries"/>.
    /// </summary>
    public IReadOnlyList<ModuleScreenSeries> Series { get; init; } = [];

    /// <summary>
    /// For a <c>table</c>: the names of the fields that have a total. The route returns the totals in a
    /// <c>totals</c> object keyed by field name, next to the rows. Each is one of the screen's
    /// fields, of a numeric type.
    /// </summary>
    public IReadOnlyList<string> TotalsFields { get; init; } = [];

    /// <summary>
    /// Values a person sets before the screen loads, sent to <see cref="Route"/> as query string
    /// values, at most 8. Not on a <c>form</c> or a screen with a <see cref="ContentType"/> source.
    /// See <see cref="ModuleScreenParameter"/>.
    /// </summary>
    public IReadOnlyList<ModuleScreenParameter> Parameters { get; init; } = [];

    /// <summary>
    /// Controls on each row that open another screen of the module, at most 10. Only on a <c>list</c>
    /// or a <c>table</c>. See <see cref="ModuleScreenLink"/>.
    /// </summary>
    public IReadOnlyList<ModuleScreenLink> Links { get; init; } = [];

    /// <summary>
    /// For a <c>stats</c>: one tile per entry, 1 to 8, in order. Empty for every other kind, and a
    /// screen of another kind that sets it is dropped. See <see cref="ModuleScreenStat"/>.
    /// </summary>
    public IReadOnlyList<ModuleScreenStat> Stats { get; init; } = [];
}

/// <summary>One series a chart plots: a numeric field of the route's rows.</summary>
/// <param name="Field">The name of one of the screen's fields, of a numeric type.</param>
/// <param name="Label">A name for the series, 1 to 60 characters after trimming, or null to use the field's label.</param>
/// <param name="Unit">A unit shown with the values, such as <c>PHP</c> or <c>%</c>, 1 to 60 characters after trimming, or null for none.</param>
public sealed record ModuleScreenSeries(string Field, string? Label = null, string? Unit = null);

/// <summary>
/// The chart types the console draws. A closed set: a type outside it drops the screen.
/// </summary>
public static class ModuleScreenChartType
{
    public const string Line = "line";
    public const string Bar = "bar";
    public const string Pie = "pie";
    public const string Donut = "donut";

    /// <summary>Every chart type, in the order above.</summary>
    public static IReadOnlyList<string> All { get; } = [Line, Bar, Pie, Donut];
}

/// <summary>One field a screen shows or edits.</summary>
/// <param name="Name">The field name: a letter, then letters, digits and underscores, at most 60 characters.</param>
/// <param name="Type">
/// A field type name from the field type registry the content model uses (such as <c>string</c>,
/// <c>int</c>, <c>money</c> or <c>datetime</c>). An unknown name drops the screen.
/// </param>
/// <param name="Label">A heading for the field, 1 to 60 characters after trimming, or null to use the name.</param>
public sealed record ModuleScreenField(string Name, string Type, string? Label = null)
{
    /// <summary>
    /// A closed list of value and label pairs the console shows in place of the raw value of a cell,
    /// and offers as the choices of a form field. Empty by default. Only on a field of type
    /// <c>string</c>, <c>int</c> or <c>choice</c>, and not on a field a chart plots, a table totals or a stat reads (its value or its previous value).
    /// See <see cref="ModuleScreenOption"/> for the limits.
    /// </summary>
    public IReadOnlyList<ModuleScreenOption> Options { get; init; } = [];
}

/// <summary>What a person can do from a screen: one call to an endpoint the module serves.</summary>
/// <param name="Name">Lowercase letters, digits and hyphens, 1 to 40 characters. Unique within the screen.</param>
/// <param name="Label">1 to 60 characters after trimming, no control or format characters.</param>
/// <param name="Method"><c>POST</c>, <c>PUT</c>, <c>PATCH</c> or <c>DELETE</c>.</param>
/// <param name="Path">
/// A path under <see cref="IBarakoModule.ConsoleRoutePrefix"/>: <c>/api/</c> segments of letters,
/// digits, hyphens and underscores, where a segment may also be a <c>{name}</c> placeholder. The
/// console fills a placeholder from the row's field of the same name, so the name must be one of the
/// screen's field names or the screen is dropped. At most
/// 200 characters. No query, no <c>..</c>, no scheme, no host, and never under <c>/api/auth</c> (the auth route check ignores case).
/// </param>
public sealed record ModuleScreenAction(string Name, string Label, string Method, string Path);

/// <summary>
/// The screen kinds core accepts. A closed set that grows on purpose, for every module at once,
/// not by a module asking for free-form layout.
/// </summary>
public static class ModuleScreenKind
{
    public const string List = "list";
    public const string Form = "form";
    public const string Detail = "detail";
    public const string Chart = "chart";
    public const string Table = "table";
    public const string Stats = "stats";

    /// <summary>Every kind, in the order above.</summary>
    public static IReadOnlyList<string> All { get; } = [List, Form, Detail, Chart, Table, Stats];
}
