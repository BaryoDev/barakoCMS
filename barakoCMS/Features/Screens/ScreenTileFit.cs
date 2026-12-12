using barakoCMS.Models;

namespace barakoCMS.Features.Screens;

/// <summary>Whether a saved query is one a tile can read, judged from the query alone, with no role and no database.</summary>
internal static class ScreenTileFit
{
    /// <summary>A sentence that says why the query does not fit the tile, or null. It starts in lower case.</summary>
    public static string? Problem(ScreenTile tile, QueryDefinition query)
    {
        if (!query.IsAggregate)
        {
            return "the saved query returns rows, and a tile needs an aggregate query.";
        }

        var groups = query.GroupBy?.Count ?? 0;
        if (tile.Kind == ScreenTileKinds.Number && groups > 0)
        {
            return "a number tile needs a query with no group by.";
        }

        if (tile.Kind == ScreenTileKinds.Chart && groups != 1)
        {
            return "a chart needs a query with exactly one group by.";
        }

        foreach (var alias in Aliases(tile))
        {
            if (!query.Measures!.Any(m => string.Equals(m?.As, alias, StringComparison.Ordinal)))
            {
                return $"the saved query has no measure '{alias}'.";
            }
        }

        return (tile.From is not null || tile.To is not null) && query.Range is null
            ? "the saved query has no range, so 'from' and 'to' have nothing to move."
            : null;
    }

    private static IEnumerable<string> Aliases(ScreenTile tile) => tile.Kind switch
    {
        ScreenTileKinds.Number => tile.Measure is null ? [] : [tile.Measure],
        ScreenTileKinds.Chart => tile.Series.Select(s => s.Field),
        _ => [],
    };
}
