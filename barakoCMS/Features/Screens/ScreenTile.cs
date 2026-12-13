using System.Text.Json.Serialization;

namespace barakoCMS.Features.Screens;

internal static class ScreenTileKinds
{
    public const string Number = "number";
    public const string Table = "table";
    public const string Chart = "chart";

    public static readonly IReadOnlyList<string> All = [Number, Table, Chart];
}

/// <summary>The only parameter type a dashboard has: a day that moves the date range of a saved query.</summary>
internal static class ScreenParameterTypes
{
    public const string Date = "date";
}

/// <summary>
/// One tile of a stored dashboard: a figure, a table or a chart over a saved aggregate query. It keeps
/// the slug of the query and the names of the measures it reads, never the query itself.
/// </summary>
internal sealed class ScreenTile
{
    public string Name { get; set; } = string.Empty;

    /// <summary>One of <see cref="ScreenTileKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary>The slug of a saved aggregate query of this tenant. Empty for a tile that names a <see cref="Source"/>.</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>The name of a tile source a module added, in place of a query. Null for a query tile, and then not written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; set; }

    /// <summary>What the source is told about the tile. Null when there are none, and then not written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Settings { get; set; }

    /// <summary>A number tile: the name of the measure of the query that holds the figure.</summary>
    public string? Measure { get; set; }

    public string? Unit { get; set; }

    public string? ChartType { get; set; }

    public List<ScreenTileSeries> Series { get; set; } = [];

    /// <summary>The name of the dashboard parameter that replaces the start of the query's range.</summary>
    public string? From { get; set; }

    /// <summary>The name of the dashboard parameter that replaces the end of the query's range.</summary>
    public string? To { get; set; }
}

internal sealed class ScreenTileSeries
{
    /// <summary>The name of a measure of the tile's query.</summary>
    public string Field { get; set; } = string.Empty;

    public string? Label { get; set; }

    public string? Unit { get; set; }
}

internal sealed class ScreenParameter
{
    public string Name { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string? Label { get; set; }

    /// <summary>A day written yyyy-MM-dd, or null for none.</summary>
    public string? Default { get; set; }

    public bool Required { get; set; }
}

/// <summary>A tile as a save body holds it, which is also how a config document writes it.</summary>
internal sealed class ScreenTileBody
{
    /// <summary>Lowercase letters, digits and hyphens, 1 to 40 characters. Unique in the dashboard.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><c>number</c>, <c>table</c> or <c>chart</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>1 to 60 characters, no control or format characters.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>The slug of a saved aggregate query. A tile names this or a <see cref="Source"/>, not both.</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>
    /// The name of a tile source a module added, such as <c>Shop.revenue</c>, in place of <see cref="Query"/>. The source
    /// answers the figures and the tile is drawn as its <see cref="Kind"/>.
    /// </summary>
    public string? Source { get; set; }

    /// <summary>What the source is told: up to 20 entries of text, 4096 bytes in all. Only with a <see cref="Source"/>.</summary>
    public Dictionary<string, string>? Settings { get; set; }

    /// <summary>A number tile only: the name of a measure of the query.</summary>
    public string? Measure { get; set; }

    /// <summary>A number tile only: what the figure is counted in, 1 to 60 characters.</summary>
    public string? Unit { get; set; }

    /// <summary>A chart tile only: <c>line</c>, <c>bar</c>, <c>pie</c> or <c>donut</c>.</summary>
    public string? ChartType { get; set; }

    /// <summary>A chart tile only: 1 to 8 measures of the query. A pie or donut takes one.</summary>
    public List<ScreenSeriesBody>? Series { get; set; }

    /// <summary>The name of a declared parameter that replaces the start of the query's range.</summary>
    public string? From { get; set; }

    /// <summary>The name of a declared parameter that replaces the end of the query's range.</summary>
    public string? To { get; set; }
}

internal sealed class ScreenSeriesBody
{
    public string Field { get; set; } = string.Empty;

    public string? Label { get; set; }

    public string? Unit { get; set; }
}

internal sealed class ScreenParameterBody
{
    /// <summary>A letter, then letters, digits and underscores, at most 60 characters.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Only <c>date</c>.</summary>
    public string Type { get; set; } = string.Empty;

    public string? Label { get; set; }

    /// <summary>A real day written yyyy-MM-dd, in the years 2 to 9998.</summary>
    public string? Default { get; set; }

    public bool Required { get; set; }

    /// <summary>Not allowed on a dashboard. Read only so that it is refused by name.</summary>
    public List<ScreenOptionBody>? Choices { get; set; }

    /// <summary>Not allowed on a dashboard. Read only so that it is refused by name.</summary>
    public string? ChoicesRoute { get; set; }
}

internal sealed class ScreenOptionBody
{
    public string Value { get; set; } = string.Empty;

    public string? Label { get; set; }
}
