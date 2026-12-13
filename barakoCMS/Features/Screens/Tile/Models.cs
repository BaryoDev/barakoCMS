using barakoCMS.Features.Queries.Run;

namespace barakoCMS.Features.Screens.Tile;

/// <summary>
/// One tile's figures for the caller who asked. <c>rows</c> and <c>totals</c> are what the run route answers for the
/// same saved query, caller and dates, with the rows cut to <see cref="ScreenLimits.TileRows"/>.
/// </summary>
internal sealed class Response
{
    /// <summary>The tile's name.</summary>
    public string Tile { get; init; } = string.Empty;

    /// <summary><c>number</c>, <c>table</c> or <c>chart</c>.</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>The names of the group columns of the rows, in the order the query groups. Empty for a number tile.</summary>
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>The names of the measure columns of the rows and the totals.</summary>
    public IReadOnlyList<string> Measures { get; init; } = [];

    /// <summary>The number of groups the query made, which is more than the rows when <see cref="Truncated"/>.</summary>
    public int Count { get; init; }

    /// <summary>True when there were more groups than rows are answered with. Only a table tile is cut.</summary>
    public bool Truncated { get; init; }

    public IReadOnlyList<Dictionary<string, object?>> Rows { get; init; } = [];

    /// <summary>Every measure over the whole set, ignoring the grouping and the cut.</summary>
    public Dictionary<string, object?> Totals { get; init; } = new();
}

/// <summary>The sentences the route answers with. Each is fixed text, so what a refusal says does not depend on the caller or the query.</summary>
internal static class TileMessages
{
    /// <summary>The answer to every refusal that comes from the saved query or from the caller's own rules.</summary>
    public const string Unavailable = "This tile is not available to you.";

    private const string Narrow = "Narrow it with a filter or a date range.";

    /// <summary>
    /// The text of a refusal about the size of the work. Two of the run route's texts (a value too big for the database, a
    /// total too large to report) do not say what to do, and the run route's answer is not changed, so the tile adds it.
    /// </summary>
    public static string Capacity(string refusal) =>
        refusal.Contains("Narrow", StringComparison.Ordinal) ? refusal : $"{refusal} {Narrow}";

    /// <summary>The answer when a module's tile source throws or answers a shape its tile cannot draw. It says nothing the source wrote.</summary>
    public const string SourceFailed = "This tile could not be computed.";

    public static readonly string TooManyGroups = $"A chart shows at most {ScreenLimits.TileRows} groups. Narrow the dates.";
}

/// <summary>What a finished run of a tile's query answers with.</summary>
internal static class TileAnswer
{
    /// <summary>The answer for <paramref name="tile"/>, or null when a chart has more groups than it shows.</summary>
    public static Response? Of(ScreenTile tile, AggregateResult result)
    {
        var count = result.Rows.Count;
        var cut = count > ScreenLimits.TileRows;
        if (cut && tile.Kind == ScreenTileKinds.Chart)
        {
            return null;
        }

        return new Response
        {
            Tile = tile.Name,
            Kind = tile.Kind,
            Groups = result.GroupColumns,
            Measures = result.MeasureColumns,
            Count = count,
            Truncated = cut,
            Rows = cut ? [.. result.Rows.Take(ScreenLimits.TileRows)] : result.Rows,
            Totals = result.Totals,
        };
    }
}
