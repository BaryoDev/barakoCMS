using System.Text.Json.Serialization;

namespace barakoCMS.Features.Screens;

/// <summary>
/// A list, form or dashboard screen a tenant's admin stores, drawn by the console from the same shape a
/// module's screen has (<c>ModuleScreenSummary</c>).
/// </summary>
/// <remarks>
/// Internal on purpose: the stored shape is not package surface, and the JSON the routes answer with
/// is <see cref="ScreenResponse"/>. A role is kept by id, so a rename keeps the screen working, and
/// answered by name. A field keeps only its name and label: the type is read from the content type
/// when the screen is served, so it cannot drift from the type it describes.
/// </remarks>
internal sealed class ScreenDefinition
{
    public Guid Id { get; set; }

    /// <summary>Unique within a tenant. Fixed after the screen is created.</summary>
    public string Slug { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary><see cref="ScreenKinds.List"/>, <see cref="ScreenKinds.Form"/> or <see cref="ScreenKinds.Dashboard"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The content type of a list or form. Empty for a dashboard, whose tiles read saved queries.</summary>
    public string ContentType { get; set; } = string.Empty;

    public List<ScreenField> Fields { get; set; } = [];

    public List<ScreenAction> Actions { get; set; } = [];

    /// <summary>
    /// The tiles of a dashboard. Null for a list or form, and for a row stored before dashboards: the member is then not
    /// written, so a list or form row holds exactly the members it held before.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ScreenTile>? Tiles { get; set; }

    /// <summary>The date parameters of a dashboard, which its tiles move their saved range with. Null when there are none, as <see cref="Tiles"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ScreenParameter>? Parameters { get; set; }

    /// <summary>Ids of the roles the screen is for, as text. A caller sees the screen when any of their roles is listed.</summary>
    public List<string> RoleIds { get; set; } = [];

    public int Order { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public Guid? UpdatedBy { get; set; }
}

internal sealed class ScreenField
{
    public string Name { get; set; } = string.Empty;

    public string? Label { get; set; }
}

internal sealed class ScreenAction
{
    public string Name { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    /// <summary><see cref="ScreenActionKinds.Transition"/> or <see cref="ScreenActionKinds.Workflow"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The name of the lifecycle transition or of the workflow.</summary>
    public string Target { get; set; } = string.Empty;
}

internal static class ScreenKinds
{
    public const string List = "list";
    public const string Form = "form";
    public const string Dashboard = "dashboard";

    public static readonly IReadOnlyList<string> Stored = [List, Form, Dashboard];
}

internal static class ScreenActionKinds
{
    public const string Transition = "transition";
    public const string Workflow = "workflow";

    public static readonly IReadOnlyList<string> All = [Transition, Workflow];
}

/// <summary>What a stored screen is held to. The numbers are module screens' (see <c>ModuleCatalogue</c>), and a test pins that.</summary>
internal static class ScreenLimits
{
    public const int Fields = barakoCMS.Modules.ModuleCatalogue.MaxScreenFields;
    public const int Actions = barakoCMS.Modules.ModuleCatalogue.MaxScreenActions;
    public const int TextLength = barakoCMS.Modules.ModuleCatalogue.MaxScreenTextLength;
    public const int SlugLength = 40;

    public const int ScreensPerTenant = 100;
    public const int RolesPerScreen = 20;
    public const int ActionTargetLength = 120;
    public const int RoleEntryLength = 100;
    public const int ErrorsReported = 20;

    public const int TilesPerDashboard = 12;

    /// <summary>What a module tile's settings are held to, so a source is never handed more than this.</summary>
    public const int TileSettingEntries = 20;
    public const int TileSettingKeyLength = 60;
    public const int TileSettingsBytes = 4096;

    /// <summary>How many sentences a source may give for one tile, and how long each is cut to.</summary>
    public const int SourceMessagesPerTile = 5;
    public const int SourceMessageLength = 300;

    /// <summary>The most rows a module tile source may return. A saved query makes at most this many groups too.</summary>
    /// <summary>
    /// How many runs of one module tile source, for one tenant, may still be going after their callers were answered before
    /// that tenant's tiles of the source are refused until one ends.
    /// </summary>
    public const int TileSourceStraysPerTenant = 4;

    /// <summary>The same count for the host, over all tenants, for one source. It is the hard ceiling: what leaks (a scope, a thread) is the host's.</summary>
    public const int TileSourceStraysPerHost = 16;

    public const int TileSourceRows = barakoCMS.Features.Queries.Run.AggregateQuery.MaxGroups;

    /// <summary>The most rows one tile answers with. A table tile past it is cut and says so, and a chart past it is refused.</summary>
    public const int TileRows = 100;
    public const int ParametersPerDashboard = barakoCMS.Modules.ModuleCatalogue.MaxScreenParameters;
    public const int SeriesPerChart = barakoCMS.Modules.ModuleCatalogue.MaxChartSeries;

    /// <summary>
    /// The most JSON a save body's tile or parameter is read from. The largest legal tile (8 series, every text at its
    /// limit and written with escapes) is about half of it, so only a tile no check could take is refused by size.
    /// The exception is a module tile's settings: 4096 bytes of text written wholly as <c>\u00XX</c> escapes (control
    /// characters, which no client writes) are 6 times that, so they are refused here, as a tile too large, before the
    /// settings limit is read. The settings limit is checked on the parsed value and stays the one that counts for text.
    /// </summary>
    public const int BodyItemBytes = 16 * 1024;
}
