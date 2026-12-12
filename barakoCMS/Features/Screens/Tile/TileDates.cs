using System.Globalization;
using barakoCMS.Features.Queries.Run;

namespace barakoCMS.Features.Screens.Tile;

/// <summary>
/// The first and last day a tile runs for, as <c>yyyy-MM-dd</c>, or the sentence that says which parameter is wrong.
/// A day that is null leaves that end of the query's saved range as it is. <see cref="Broken"/> is true when the stored
/// tile names a parameter its dashboard does not declare, which no request can mend.
/// </summary>
internal sealed record TileDates(string? From, string? To, string? Problem, bool Broken = false)
{
    /// <summary>
    /// Reads the days the tile binds from the query string of the request. Only a parameter the tile binds is read, so a
    /// name the dashboard does not declare, or one another tile uses, is never looked at and never echoed.
    /// </summary>
    public static TileDates Read(ScreenDefinition screen, ScreenTile tile, IQueryCollection query)
    {
        if (Undeclared(screen, tile.From) || Undeclared(screen, tile.To))
        {
            return new TileDates(null, null, null, Broken: true);
        }

        var from = One(screen, tile.From, query, out var fromProblem);
        var to = One(screen, tile.To, query, out var toProblem);
        if (fromProblem is not null || toProblem is not null)
        {
            return new TileDates(null, null, fromProblem ?? toProblem);
        }

        if (from is { } start && to is { } end && start > end)
        {
            return new TileDates(null, null, $"The parameter '{tile.From}' is later than '{tile.To}'.");
        }

        return new TileDates(Text(from), Text(to), null);
    }

    private static ScreenParameter? Declared(ScreenDefinition screen, string? name) =>
        screen.Parameters?.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && ScreenTileShape.IsParameterName(p.Name));

    private static bool Undeclared(ScreenDefinition screen, string? name) => name is not null && Declared(screen, name) is null;

    private static string? Text(DateOnly? day) => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? One(ScreenDefinition screen, string? name, IQueryCollection query, out string? problem)
    {
        problem = null;
        if (name is null)
        {
            return null;
        }

        var declared = Declared(screen, name)!;

        var sent = query[declared.Name];
        if (sent.Count > 1)
        {
            problem = $"The parameter '{declared.Name}' was sent more than once.";
            return null;
        }

        var text = sent.Count == 1 && !string.IsNullOrWhiteSpace(sent[0]) ? sent[0]!.Trim() : declared.Default;
        if (text is null)
        {
            problem = declared.Required ? $"The parameter '{declared.Name}' is required." : null;
            return null;
        }

        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            && AggregateQuery.IsSupportedDay(day))
        {
            return day;
        }

        problem = $"The parameter '{declared.Name}' must be written yyyy-MM-dd, in the years 2 to 9998.";
        return null;
    }
}
