using Microsoft.Extensions.Logging.Abstractions;
using barakoCMS.Features.Queries.Run;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Features.Screens;

/// <summary>
/// The lookups a dashboard's tiles need: each saved query is one of this tenant that a tile can read,
/// and every role the dashboard is for can run it. These sentences name the query and its fields, so a
/// save runs them only for a caller who holds <c>manage_queries</c>, which is what reads that detail.
/// </summary>
internal sealed class ScreenTileRules(IDocumentSession session, ScreenRules rules, ScreenTileSources sources)
{
    public async Task CheckAsync(
        List<ScreenTile> tiles, List<Role> roles, User carrier, ScreenChecked result, ScreenCheckContext context, CancellationToken ct)
    {
        await LoadAsync(tiles, context, ct);

        var runnable = new List<(ScreenTile Tile, QueryDefinition Query)>();
        foreach (var tile in tiles)
        {
            if (tile.Source is not null)
            {
                SourceProblems(tile, result);
                continue;
            }

            var query = context.Queries.GetValueOrDefault(tile.Query);
            var problem = query is null ? MissingQuery(tile.Query, context) : ScreenTileFit.Problem(tile, query);
            if (problem is not null)
            {
                ScreenRules.Add(result, "tiles", $"Tile '{tile.Name}': {problem}");
            }
            else
            {
                runnable.Add((tile, query!));
            }
        }

        foreach (var (tile, query) in runnable)
        {
            // The content type is one answer for every role, so a query whose type is gone is reported once, not once a role.
            var (type, problem) = await rules.LookupTypeAsync(query.ContentType, context, ct);
            if (type is null)
            {
                ScreenRules.Add(result, "tiles", $"Tile '{tile.Name}': the saved query cannot run. {ScreenShape.Quote(problem, 300)}");
                continue;
            }

            await JudgeRolesAsync(tile, (query, type), roles, carrier, result, context, ct);
        }
    }

    /// <summary>
    /// What is said of a tile whose query is not stored. The save route's sentence, and for a document that has its own
    /// <c>queries</c> section, one that names the document and the tenant: a query the document holds is not stored only
    /// when that section was not applied, and any other is in neither.
    /// </summary>
    private static string MissingQuery(string slug, ScreenCheckContext context) => context.DocumentQueries switch
    {
        null => $"no saved query '{slug}' exists in this tenant.",
        { } held when held.Contains(slug) =>
            $"the saved query '{slug}' is in the queries section of this document, which is not applied while this document has errors, so this tile cannot be checked against it.",
        _ => $"neither the queries section of this document nor this tenant has a saved query '{slug}'.",
    };

    /// <summary>Asks for the live queries a document's tiles name that no earlier check has asked about, once.</summary>
    private async Task LoadAsync(List<ScreenTile> tiles, ScreenCheckContext context, CancellationToken ct)
    {
        var wanted = tiles.Where(t => t.Source is null).Select(t => t.Query).Where(q => !context.Queries.ContainsKey(q)).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        var found = await session.Query<QueryDefinition>().Where(q => q.Slug.In(wanted) && q.DeletedAt == null).ToListAsync(ct);
        foreach (var slug in wanted)
        {
            context.Queries[slug] = found.FirstOrDefault(q => string.Equals(q.Slug, slug, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// A module tile: the source must be installed, and says for itself whether its settings fit the tile. There is no query to
    /// plan for a role, so who may read what the source answers is the source's to judge when the tile is fetched. What a source
    /// says is quoted and cut, and a source that throws is told as a fixed sentence with none of its text.
    /// </summary>
    private void SourceProblems(ScreenTile tile, ScreenChecked result)
    {
        var who = $"Tile '{tile.Name}': ";
        if (!sources.IsInstalled(tile.Source!))
        {
            ScreenRules.Add(result, "tiles", $"{who}the tile source '{tile.Source}' is not installed on this server.");
            return;
        }

        IReadOnlyList<string> said;
        try
        {
            said = ValidateWith(tile);
        }
        catch (Exception)
        {
            ScreenRules.Add(result, "tiles", $"{who}the tile source '{tile.Source}' could not check these settings.");
            return;
        }

        foreach (var line in (said ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).Take(ScreenLimits.SourceMessagesPerTile))
        {
            ScreenRules.Add(result, "tiles", $"{who}{ScreenShape.Quote(line, ScreenLimits.SourceMessageLength)}");
        }
    }

    /// <summary>Asks a new instance of the source about the tile's settings, and gives the instance up. Whatever it throws is the caller's to catch.</summary>
    private IReadOnlyList<string> ValidateWith(ScreenTile tile)
    {
        var source = sources.Create(tile.Source!)!;
        try
        {
            return source.Validate(
                tile.Settings ?? new Dictionary<string, string>(),
                new ScreenTileShapeInfo(tile.Kind, tile.Measure, tile.ChartType, [.. tile.Series.Select(s => s.Field)], tile.From is not null, tile.To is not null));
        }
        finally
        {
            ScreenTileSources.ReleaseAsync(source, NullLogger.Instance).GetAwaiter().GetResult();
        }
    }

    private async Task JudgeRolesAsync(
        ScreenTile tile, (QueryDefinition Query, ContentTypeDefinition Type) read, List<Role> roles, User carrier, ScreenChecked result,
        ScreenCheckContext context, CancellationToken ct)
    {
        foreach (var role in roles)
        {
            if (result.Errors.Count >= ScreenLimits.ErrorsReported)
            {
                return;
            }

            if (await RefusalAsync(role, read, carrier, context, ct) is { } refusal)
            {
                ScreenRules.Add(result, "tiles", $"Tile '{tile.Name}': the role '{role.Name}' cannot run the saved query. {refusal}");
            }
        }
    }

    /// <summary>Why the role cannot run the query, or null. Asked once for each role and query of a document.</summary>
    private async Task<string?> RefusalAsync(
        Role role, (QueryDefinition Query, ContentTypeDefinition Type) read, User carrier, ScreenCheckContext context, CancellationToken ct)
    {
        if (!context.Plans.TryGetValue((role.Id, read.Query.Slug), out var refusal))
        {
            context.Plans[(role.Id, read.Query.Slug)] = refusal = await PlanAsync(role, read.Query, read.Type, carrier, context, ct);
        }

        return refusal;
    }

    private async Task<string?> PlanAsync(
        Role role, QueryDefinition query, ContentTypeDefinition type, User carrier, ScreenCheckContext context, CancellationToken ct)
    {
        // A role with no Read rule on the type makes the plan read nothing, which may still plan cleanly.
        var reading = await rules.ReadingOfAsync(role, carrier, context, ct);
        if (!await ScreenRules.CanReadAsync(reading, type, carrier, ct))
        {
            return $"The role has no Read rule on '{type.Name}', so it reads nothing there.";
        }

        // RequireReadRules as the tile route sets it, so a role the tile would refuse is refused here and named.
        var planned = await new AggregateQuery(session, reading.Resolver, reading.Judge) { RequireReadRules = true }
            .RunAsync(query, reading.Principal, null, null, execute: false, ct);
        return planned.Refusal is null ? null : ScreenShape.Quote(planned.Refusal, 300);
    }
}
