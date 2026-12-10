using barakoCMS.Models;

namespace barakoCMS.Features.Modules.List;

/// <summary>
/// Defaults to the largest page, like every other administrative list. A deployment runs a handful
/// of modules, so a caller asking nothing should get all of them.
/// </summary>
/// <remarks>
/// Inheriting the shared list request brings a <c>sortOrder</c> the handler does not read, so the
/// generated client advertises a parameter that changes nothing. Matching the other list endpoints
/// beats a bespoke request type here, and the fixed order is documented rather than left to be
/// discovered: see docs/module-inventory.md.
/// </remarks>
internal sealed class ListModulesRequest : ListRequest;

/// <summary>
/// What core will say about a module: the name it registered under, the module contract version it
/// declared, whether the enabled list let it run, and what the schema preflight found for it.
/// Nothing else is safe to publish here, because everything else a module knows is about the
/// deployment rather than about the module.
/// </summary>
/// <param name="Name"><see cref="barakoCMS.Modules.IBarakoModule.Name"/>, verbatim.</param>
/// <param name="ContractVersion">
/// <see cref="barakoCMS.Modules.IBarakoModule.ContractVersion"/>. Zero means the module did not
/// state one, which the contract accepts, so zero is an answer rather than a missing value.
/// </param>
/// <param name="Enabled">
/// Whether the module runs in this process. False means it was added or discovered and then left
/// out by <c>BarakoCMS:Modules:Enabled</c>; a module that is not installed at all is not listed.
/// </param>
/// <param name="SchemaState">
/// One of <see cref="barakoCMS.Modules.ModuleSchemaState"/>: <c>ready</c> when the preflight found
/// nothing the store would refuse, <c>needs-migration</c> when the module wanted a change to an
/// existing object, <c>unknown</c> when the preflight did not run for it (switched off, or the
/// module is not enabled).
/// </param>
/// <param name="SchemaChanges">
/// The existing database objects the module wanted to change, by qualified name. Empty unless
/// <paramref name="SchemaState"/> is <c>needs-migration</c>.
/// </param>
/// <param name="PackageId">The NuGet package id, or null when the module does not state one.</param>
/// <param name="PackageVersion">The package version, or null when unstated.</param>
/// <param name="Category">One of <see cref="barakoCMS.Modules.ModuleCategory"/>, or null.</param>
/// <param name="Description">A one-line description, or null.</param>
/// <param name="Glyph">An icon name from the console's icon set, or null.</param>
/// <param name="Cards">
/// The console cards the module declared and core accepted. Empty when the module is not enabled.
/// </param>
/// <param name="Screens">
/// The console screens the module declared and core accepted, and only those whose capability the
/// caller holds, ordered by their declared position. Empty when the module is not enabled or declares none.
/// </param>
/// <param name="ConsoleRoutePrefix">
/// The path prefix every route and action of the module's screens sits at or under, such as
/// <c>/api/feature-flags</c>, so a console can scope a screen's actions to the module's own routes.
/// Null when the module declares none or the caller sees none of its screens.
/// </param>
internal sealed record ModuleSummary(
    string Name,
    int ContractVersion,
    bool Enabled,
    string SchemaState,
    IReadOnlyList<string> SchemaChanges,
    string? PackageId = null,
    string? PackageVersion = null,
    string? Category = null,
    string? Description = null,
    string? Glyph = null,
    IReadOnlyList<ModuleCardSummary>? Cards = null,
    IReadOnlyList<ModuleScreenSummary>? Screens = null,
    string? ConsoleRoutePrefix = null)
{
    public IReadOnlyList<ModuleCardSummary> Cards { get; init; } = Cards ?? [];

    public IReadOnlyList<ModuleScreenSummary> Screens { get; init; } = Screens ?? [];
}

/// <summary>One console card: where to draw it from and what to call it.</summary>
/// <param name="Id"><see cref="barakoCMS.Modules.ConsoleCard.Id"/>.</param>
/// <param name="Title"><see cref="barakoCMS.Modules.ConsoleCard.Title"/>, trimmed.</param>
/// <param name="Route"><see cref="barakoCMS.Modules.ConsoleCard.Route"/>.</param>
/// <param name="RefreshLabel"><see cref="barakoCMS.Modules.ConsoleCard.RefreshLabel"/>, trimmed, or null for no button.</param>
internal sealed record ModuleCardSummary(string Id, string Title, string Route, string? RefreshLabel);

/// <summary>One console screen a caller may see: its kind and the parameters the console renders it from.</summary>
/// <param name="Kind"><see cref="barakoCMS.Modules.ModuleScreen.Kind"/>.</param>
/// <param name="Slug"><see cref="barakoCMS.Modules.ModuleScreen.Slug"/>.</param>
/// <param name="Title"><see cref="barakoCMS.Modules.ModuleScreen.Title"/>, trimmed.</param>
/// <param name="ContentType"><see cref="barakoCMS.Modules.ModuleScreen.ContentType"/>, or null.</param>
/// <param name="Route"><see cref="barakoCMS.Modules.ModuleScreen.Route"/>, or null.</param>
/// <param name="Fields">The fields, by field type registry name.</param>
/// <param name="Actions">The calls a person can make from the screen.</param>
/// <param name="ChartType"><see cref="barakoCMS.Modules.ModuleScreen.ChartType"/> of a chart, else null.</param>
/// <param name="XField"><see cref="barakoCMS.Modules.ModuleScreen.XField"/> of a chart, else null.</param>
/// <param name="Series">The series of a chart, empty for any other kind.</param>
/// <param name="TotalsFields">The fields of a table the route returns a total for, empty for any other kind.</param>
/// <param name="Links">The controls on each row that open another screen the caller can see, empty when there are none.</param>
/// <param name="Parameters">The values a person can set before the screen loads, empty when it takes none.</param>
/// <param name="Stats">The tiles of a stats screen, in order, empty for any other kind.</param>
/// <param name="Order">
/// The position among the screens this caller sees, 0 to n-1 in array order. Not the declared
/// <see cref="barakoCMS.Modules.ModuleScreen.Order"/>, so a gap does not show a hidden screen.
/// </param>
internal sealed record ModuleScreenSummary(
    string Kind,
    string Slug,
    string Title,
    string? ContentType,
    string? Route,
    IReadOnlyList<ModuleScreenFieldSummary> Fields,
    IReadOnlyList<ModuleScreenActionSummary> Actions,
    int Order,
    string? ChartType,
    string? XField,
    IReadOnlyList<ModuleScreenSeriesSummary> Series,
    IReadOnlyList<string> TotalsFields,
    IReadOnlyList<ModuleScreenLinkSummary> Links,
    IReadOnlyList<ModuleScreenParameterSummary> Parameters,
    IReadOnlyList<ModuleScreenStatSummary> Stats)
{
    /// <summary>
    /// The summary of a screen. A link is kept only when its target is in <paramref name="visibleSlugs"/>,
    /// the slugs of the screens this caller sees, so a hidden screen's slug is not in what the caller reads.
    /// </summary>
    public static ModuleScreenSummary From(
        barakoCMS.Modules.ModuleScreen screen, int position, IReadOnlySet<string> visibleSlugs) => new(
        screen.Kind,
        screen.Slug,
        screen.Title,
        screen.ContentType,
        screen.Route,
        screen.Fields.Select(f => new ModuleScreenFieldSummary(
            f.Name, f.Type, f.Label, f.Options.Select(o => new ModuleScreenOptionSummary(o.Value, o.Label)).ToArray())).ToArray(),
        screen.Actions.Select(a => new ModuleScreenActionSummary(a.Name, a.Label, a.Method, a.Path)).ToArray(),
        position,
        screen.ChartType,
        screen.XField,
        screen.Series.Select(x => new ModuleScreenSeriesSummary(x.Field, x.Label, x.Unit)).ToArray(),
        screen.TotalsFields.ToArray(),
        screen.Links.Where(l => visibleSlugs.Contains(l.Screen)).Select(ModuleScreenLinkSummary.From).ToArray(),
        screen.Parameters.Select(ModuleScreenParameterSummary.From).ToArray(),
        screen.Stats.Select(x => new ModuleScreenStatSummary(x.Field, x.Label, x.Unit, x.PreviousField, x.GoodWhen)).ToArray());
}

/// <summary>One field on a screen. <paramref name="Label"/> is null when the console should use the name.</summary>
/// <param name="Name"><see cref="barakoCMS.Modules.ModuleScreenField.Name"/>.</param>
/// <param name="Type"><see cref="barakoCMS.Modules.ModuleScreenField.Type"/>, in the field type registry's own spelling.</param>
/// <param name="Label"><see cref="barakoCMS.Modules.ModuleScreenField.Label"/>, trimmed, or null.</param>
/// <param name="Options">The closed list of values and labels the field has, empty when it has none.</param>
internal sealed record ModuleScreenFieldSummary(string Name, string Type, string? Label, IReadOnlyList<ModuleScreenOptionSummary> Options);

/// <summary>One value and label pair of a closed list.</summary>
internal sealed record ModuleScreenOptionSummary(string Value, string Label);

/// <summary>One call a screen offers: a method and a path under the module's own route prefix.</summary>
internal sealed record ModuleScreenActionSummary(string Name, string Label, string Method, string Path);

/// <summary>One series a chart plots. <paramref name="Label"/> and <paramref name="Unit"/> are null when the console should use the field's label and show no unit.</summary>
internal sealed record ModuleScreenSeriesSummary(string Field, string? Label, string? Unit);

/// <summary>A value a person sets before a screen loads, sent to the screen's route as a query string value.</summary>
/// <param name="Name"><see cref="barakoCMS.Modules.ModuleScreenParameter.Name"/>.</param>
/// <param name="Type"><see cref="barakoCMS.Modules.ModuleScreenParameter.Type"/>.</param>
/// <param name="Label"><see cref="barakoCMS.Modules.ModuleScreenParameter.Label"/>, trimmed, or null.</param>
/// <param name="Default"><see cref="barakoCMS.Modules.ModuleScreenParameter.Default"/>, or null.</param>
/// <param name="Required"><see cref="barakoCMS.Modules.ModuleScreenParameter.Required"/>.</param>
/// <param name="Choices">The closed list to pick from, empty for a free value.</param>
/// <param name="ChoicesRoute"><see cref="barakoCMS.Modules.ModuleScreenParameter.ChoicesRoute"/>, or null.</param>
internal sealed record ModuleScreenParameterSummary(
    string Name,
    string Type,
    string? Label,
    string? Default,
    bool Required,
    IReadOnlyList<ModuleScreenOptionSummary> Choices,
    string? ChoicesRoute)
{
    public static ModuleScreenParameterSummary From(barakoCMS.Modules.ModuleScreenParameter p) => new(
        p.Name,
        p.Type,
        p.Label,
        p.Default,
        p.Required,
        p.Choices.Select(o => new ModuleScreenOptionSummary(o.Value, o.Label)).ToArray(),
        p.ChoicesRoute);
}

/// <summary>A control on each row that opens another screen of the module and passes values from the row.</summary>
/// <param name="Name"><see cref="barakoCMS.Modules.ModuleScreenLink.Name"/>.</param>
/// <param name="Label"><see cref="barakoCMS.Modules.ModuleScreenLink.Label"/>, trimmed.</param>
/// <param name="Screen">The slug of the screen it opens, a screen this caller can see.</param>
/// <param name="Values">The values passed from the row, empty for a blank form.</param>
internal sealed record ModuleScreenLinkSummary(string Name, string Label, string Screen, IReadOnlyList<ModuleScreenLinkValueSummary> Values)
{
    public static ModuleScreenLinkSummary From(barakoCMS.Modules.ModuleScreenLink l) => new(
        l.Name, l.Label, l.Screen, l.Values.Select(v => new ModuleScreenLinkValueSummary(v.Target, v.Field)).ToArray());
}

/// <summary>One value of a link: the field of the row it reads and where it goes on the other screen.</summary>
internal sealed record ModuleScreenLinkValueSummary(string Target, string Field);

/// <summary>
/// One tile of a stats screen: the field the route's object holds the number under, and how to show it.
/// <paramref name="Label"/> and <paramref name="Unit"/> are null when the console should use the field's label and show no unit.
/// </summary>
/// <param name="Field"><see cref="barakoCMS.Modules.ModuleScreenStat.Field"/>.</param>
/// <param name="Label"><see cref="barakoCMS.Modules.ModuleScreenStat.Label"/>, trimmed, or null.</param>
/// <param name="Unit"><see cref="barakoCMS.Modules.ModuleScreenStat.Unit"/>, trimmed, or null.</param>
/// <param name="PreviousField"><see cref="barakoCMS.Modules.ModuleScreenStat.PreviousField"/>, or null for no comparison.</param>
/// <param name="GoodWhen"><see cref="barakoCMS.Modules.ModuleScreenStat.GoodWhen"/>, <c>up</c> or <c>down</c>, or null.</param>
internal sealed record ModuleScreenStatSummary(string Field, string? Label, string? Unit, string? PreviousField, string? GoodWhen);
