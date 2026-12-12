using System.Text.Json.Serialization;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Screens;

/// <summary>
/// One tile as the console draws it. A caller gets what to draw: the title, the kind, the figures the tile
/// reads by name and the parameters that move it. Never the saved query, the content type or a filter.
/// </summary>
/// <param name="Name">The tile's slug, unique in the dashboard.</param>
/// <param name="Kind"><c>number</c>, <c>table</c> or <c>chart</c>.</param>
/// <param name="Title">What the tile is headed.</param>
/// <param name="Measure">A number tile: the name of the figure it shows.</param>
/// <param name="Unit">A number tile: what the figure is counted in.</param>
/// <param name="ChartType">A chart tile: <c>line</c>, <c>bar</c>, <c>pie</c> or <c>donut</c>.</param>
/// <param name="Series">One entry per series of a chart, and empty for the other kinds.</param>
/// <param name="From">The name of the parameter that moves the start of the tile's range.</param>
/// <param name="To">The name of the parameter that moves the end of the tile's range.</param>
internal sealed record ScreenTileResponse(
    string Name,
    string Kind,
    string Title,
    string? Measure,
    string? Unit,
    string? ChartType,
    IReadOnlyList<ScreenSeriesResponse> Series,
    string? From,
    string? To)
{
    /// <summary>The slug of the saved query. Given only in the manager's view.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Query { get; init; }

    /// <summary>The name of the tile source that answers the tile, for a tile a module's source feeds. Given only in the manager's view.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; init; }

    /// <summary>What the source is told. Given only in the manager's view, and left out when the tile has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Settings { get; init; }

    /// <summary>Why the tile cannot run now, in one sentence. Given only in the manager's view, and left out when it can.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Problem { get; init; }
}

/// <summary>Draws a stored dashboard.</summary>
internal static class ScreenDashboardView
{
    public static ScreenResponse Render(
        ScreenDefinition screen, int order, Dictionary<string, string>? roleNames, Dictionary<string, QueryDefinition>? queries,
        ScreenTileSources sources) =>
        new(screen.Kind, screen.Slug, screen.Title, null, null, [], [], order, null, null, [], [], [], ParametersOf(screen), [])
        {
            Roles = roleNames is null ? null : screen.RoleIds.Select(id => roleNames.GetValueOrDefault(id, id)).ToList(),
            Tiles = [.. (screen.Tiles ?? []).Select(t => TileOf(t, queries, sources))],
        };

    private static List<ScreenParameterResponse> ParametersOf(ScreenDefinition screen) =>
        [.. (screen.Parameters ?? []).Select(p => new ScreenParameterResponse(p.Name, p.Type, p.Label, p.Default, p.Required, [], null))];

    private static ScreenTileResponse TileOf(ScreenTile tile, Dictionary<string, QueryDefinition>? queries, ScreenTileSources sources) =>
        new(tile.Name, tile.Kind, tile.Title, tile.Measure, tile.Unit, tile.ChartType,
            [.. tile.Series.Select(s => new ScreenSeriesResponse(s.Field, s.Label, s.Unit))], tile.From, tile.To)
        {
            Query = queries is null || tile.Source is not null ? null : tile.Query,
            Source = queries is null ? null : tile.Source,
            Settings = queries is null ? null : tile.Settings,
            Problem = queries is null ? null : ProblemOf(tile, queries.GetValueOrDefault(tile.Query), sources),
        };

    /// <summary>One sentence for the manager on why a tile cannot run now, or null. Worked out from the stored query alone.</summary>
    private static string? ProblemOf(ScreenTile tile, QueryDefinition? query, ScreenTileSources sources)
    {
        if (tile.Source is not null)
        {
            return sources.IsInstalled(tile.Source) ? null : "The tile source is not installed, so the module that adds it is missing or switched off.";
        }

        if (query is null)
        {
            return "The saved query does not exist.";
        }

        if (query.DeletedAt is not null)
        {
            return "The saved query is deleted.";
        }

        var problem = ScreenTileFit.Problem(tile, query);
        return problem is null ? null : char.ToUpperInvariant(problem[0]) + problem[1..];
    }

    /// <summary>
    /// The saved queries the dashboards among <paramref name="screens"/> name, live or deleted, in the tenant of
    /// the session. One read for every 500 slugs, and a page holds at most 100 screens of 12 tiles.
    /// </summary>
    public static async Task<Dictionary<string, QueryDefinition>> QueriesAsync(
        IQuerySession session, IEnumerable<ScreenDefinition> screens, CancellationToken ct)
    {
        var slugs = screens.Where(s => s.Kind == ScreenKinds.Dashboard).SelectMany(s => s.Tiles ?? []).Where(t => t.Source is null).Select(t => t.Query)
            .Distinct(StringComparer.Ordinal).ToList();
        var found = new Dictionary<string, QueryDefinition>(StringComparer.Ordinal);
        foreach (var chunk in slugs.Chunk(500))
        {
            foreach (var query in await session.Query<QueryDefinition>().Where(q => q.Slug.In(chunk)).ToListAsync(ct))
            {
                found[query.Slug] = query;
            }
        }

        return found;
    }
}
