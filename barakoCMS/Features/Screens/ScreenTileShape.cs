using System.Globalization;
using System.Text.RegularExpressions;
using barakoCMS.Features.Queries.Run;
using barakoCMS.Infrastructure;
using barakoCMS.Modules;

namespace barakoCMS.Features.Screens;

/// <summary>
/// The checks on a dashboard's own body that need no lookup: its tiles and parameters, and the members
/// a list or form must not carry. Every message is about the body the caller sent, none about a saved query.
/// </summary>
internal static partial class ScreenTileShape
{
    private const string PlainRule = "1 to 60 characters with no control or format characters";

    public static readonly string TileShapeMessage =
        $"Each tile must be an object of at most {ScreenLimits.BodyItemBytes / 1024} KB of JSON whose members have the types a tile takes.";

    public static readonly string ParameterShapeMessage =
        $"Each parameter must be an object of at most {ScreenLimits.BodyItemBytes / 1024} KB of JSON whose members have the types a parameter takes.";

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,63}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex AliasPattern();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,59}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ParameterNamePattern();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_.-]{0,59}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex SettingKeyPattern();

    // The names a route already reads from its query string, as module screens refuse them.
    private static readonly string[] ReservedParameterNames = ["page", "pageSize", "sortOrder", "sortBy", "skip", "take", "access_token"];

    /// <summary>
    /// What a list or form in a config document must not carry, in the words the strict reader used before these members
    /// existed ("tiles: a screen has no such property."). The save routes do not ask: they ignored these members and still do.
    /// </summary>
    public static void ForeignErrors(ScreenBody body, List<(string, string)> errors)
    {
        if (body.Tiles is { Count: > 0 })
        {
            errors.Add(("tiles", "a screen has no such property."));
        }

        if (body.Parameters is { Count: > 0 })
        {
            errors.Add(("parameters", "a screen has no such property."));
        }
    }

    /// <summary>Every way a dashboard's body breaks the rules that need no lookup.</summary>
    public static void DashboardErrors(ScreenBody body, List<(string, string)> errors)
    {
        if (!string.IsNullOrEmpty(body.ContentType))
        {
            errors.Add(("contentType", "A dashboard names no content type, since its tiles read saved queries."));
        }

        if (body.Fields is { Count: > 0 })
        {
            errors.Add(("fields", "A dashboard takes no fields."));
        }

        if (body.Actions is { Count: > 0 })
        {
            errors.Add(("actions", "A dashboard takes no actions."));
        }

        TileErrors(body, errors);
        ParameterErrors(body.Parameters, errors);
    }

    private static void TileErrors(ScreenBody body, List<(string, string)> errors)
    {
        if (body.Tiles is not { Count: > 0 } tiles)
        {
            errors.Add(("tiles", "A dashboard needs at least one tile."));
            return;
        }

        if (tiles.Count > ScreenLimits.TilesPerDashboard)
        {
            errors.Add(("tiles", $"A dashboard takes at most {ScreenLimits.TilesPerDashboard} tiles."));
            return;
        }

        var declared = (body.Parameters ?? []).Where(p => p?.Name is not null).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tile in tiles)
        {
            OneTileErrors(tile, declared, seen, errors);
        }
    }

    private static void OneTileErrors(
        ScreenTileBody? tile, HashSet<string> declared, HashSet<string> seen, List<(string, string)> errors)
    {
        if (tile is null)
        {
            errors.Add(("tiles", TileShapeMessage));
            return;
        }

        if (!ScreenShape.IsSlug(tile.Name))
        {
            errors.Add(("tiles", "A tile name must be lowercase letters, digits and hyphens, 1 to 40 characters."));
            return;
        }

        var who = $"Tile '{tile.Name}': ";
        if (!seen.Add(tile.Name))
        {
            errors.Add(("tiles", $"The tile '{tile.Name}' appears twice."));
        }

        if (!ScreenShape.IsPlainText(tile.Title))
        {
            errors.Add(("tiles", $"{who}the title must be {PlainRule}."));
        }

        if (tile.Source is not null || tile.Settings is not null)
        {
            SourceErrors(tile, who, errors);
        }
        else if (tile.Query is null || !Slugs.IsValid(tile.Query))
        {
            errors.Add(("tiles", $"{who}the query must be the slug of a saved query."));
        }

        foreach (var (member, value) in new[] { ("from", tile.From), ("to", tile.To) })
        {
            if (value is not null && !declared.Contains(value))
            {
                errors.Add(("tiles", $"{who}'{member}' names no parameter this dashboard declares."));
            }
        }

        KindErrors(tile, who, errors);
    }

    /// <summary>A tile that reads a module's source: the name, no query beside it, and settings that fit the bound.</summary>
    private static void SourceErrors(ScreenTileBody tile, string who, List<(string, string)> errors)
    {
        if (tile.Source is null)
        {
            errors.Add(("tiles", $"{who}'settings' belong to a tile that names a 'source'."));
            return;
        }

        if (!ScreenTileSources.IsName(tile.Source))
        {
            errors.Add(("tiles", $"{who}the source must be the name of a tile source a module added, such as Shop.revenue."));
        }

        if (!string.IsNullOrEmpty(tile.Query))
        {
            errors.Add(("tiles", $"{who}a tile names a saved query or a tile source, not both."));
        }

        if (tile.Settings is { } settings && SettingsProblem(settings) is { } problem)
        {
            errors.Add(("tiles", $"{who}{problem}"));
        }
    }

    /// <summary>Why a tile's settings are refused, or null. Said before any source is asked, so a source never reads more than the bound.</summary>
    private static string? SettingsProblem(Dictionary<string, string> settings)
    {
        if (settings.Count > ScreenLimits.TileSettingEntries)
        {
            return $"the settings take at most {ScreenLimits.TileSettingEntries} entries.";
        }

        if (settings.Any(s => s.Value is null))
        {
            return "every setting must be text.";
        }

        if (settings.Keys.Any(k => !SettingKeyPattern().IsMatch(k)))
        {
            return $"a setting name must start with a letter, then letters, digits, dots, hyphens and underscores, at most {ScreenLimits.TileSettingKeyLength} characters.";
        }

        var bytes = settings.Sum(s => System.Text.Encoding.UTF8.GetByteCount(s.Key) + System.Text.Encoding.UTF8.GetByteCount(s.Value));
        return bytes > ScreenLimits.TileSettingsBytes
            ? $"the settings take at most {ScreenLimits.TileSettingsBytes} bytes of text in all, names and values together."
            : null;
    }

    private static void KindErrors(ScreenTileBody tile, string who, List<(string, string)> errors)
    {
        if (tile.Kind is null || !ScreenTileKinds.All.Contains(tile.Kind, StringComparer.Ordinal))
        {
            errors.Add(("tiles", $"{who}the kind must be 'number', 'table' or 'chart'."));
            return;
        }

        foreach (var member in GivenMembers(tile).Where(m => !Allowed(tile.Kind).Contains(m)))
        {
            errors.Add(("tiles", $"{who}a {tile.Kind} tile takes no '{member}'."));
        }

        if (tile.Kind == ScreenTileKinds.Number)
        {
            NumberErrors(tile, who, errors);
        }
        else if (tile.Kind == ScreenTileKinds.Chart)
        {
            ChartErrors(tile, who, errors);
        }
    }

    private static List<string> GivenMembers(ScreenTileBody tile)
    {
        var given = new List<string>();
        if (tile.Measure is not null)
        {
            given.Add("measure");
        }

        if (tile.Unit is not null)
        {
            given.Add("unit");
        }

        if (tile.ChartType is not null)
        {
            given.Add("chartType");
        }

        if (tile.Series is { Count: > 0 })
        {
            given.Add("series");
        }

        return given;
    }

    private static string[] Allowed(string kind) => kind switch
    {
        ScreenTileKinds.Number => ["measure", "unit"],
        ScreenTileKinds.Chart => ["chartType", "series"],
        _ => [],
    };

    private static void NumberErrors(ScreenTileBody tile, string who, List<(string, string)> errors)
    {
        if (tile.Measure is null || !AliasPattern().IsMatch(tile.Measure))
        {
            errors.Add(("tiles", $"{who}a number tile needs a measure, the name a measure of its query is given."));
        }

        if (tile.Unit is not null && !ScreenShape.IsPlainText(tile.Unit))
        {
            errors.Add(("tiles", $"{who}the unit must be {PlainRule}."));
        }
    }

    private static void ChartErrors(ScreenTileBody tile, string who, List<(string, string)> errors)
    {
        if (tile.ChartType is null || !ModuleScreenChartType.All.Contains(tile.ChartType, StringComparer.Ordinal))
        {
            errors.Add(("tiles", $"{who}the chart type must be one of {string.Join(", ", ModuleScreenChartType.All)}."));
        }

        var series = tile.Series ?? [];
        if (series.Count == 0)
        {
            errors.Add(("tiles", $"{who}a chart needs at least one series."));
        }
        else if (series.Count > ScreenLimits.SeriesPerChart)
        {
            errors.Add(("tiles", $"{who}a chart takes at most {ScreenLimits.SeriesPerChart} series."));
        }
        else if (series.Count > 1 && tile.ChartType is ModuleScreenChartType.Pie or ModuleScreenChartType.Donut)
        {
            errors.Add(("tiles", $"{who}a {tile.ChartType} chart takes one series."));
        }
        else
        {
            SeriesErrors(series, who, errors);
        }
    }

    private static void SeriesErrors(List<ScreenSeriesBody> series, string who, List<(string, string)> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var one in series)
        {
            if (one?.Field is null || !AliasPattern().IsMatch(one.Field))
            {
                errors.Add(("tiles", $"{who}a series field must be the name of a measure of the query."));
            }
            else if (!seen.Add(one.Field))
            {
                errors.Add(("tiles", $"{who}the series field '{one.Field}' appears twice."));
            }
            else if ((one.Label is not null && !ScreenShape.IsPlainText(one.Label)) || (one.Unit is not null && !ScreenShape.IsPlainText(one.Unit)))
            {
                errors.Add(("tiles", $"{who}the label and unit of series '{one.Field}' must be {PlainRule}."));
            }
        }
    }

    private static void ParameterErrors(List<ScreenParameterBody>? parameters, List<(string, string)> errors)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return;
        }

        if (parameters.Count > ScreenLimits.ParametersPerDashboard)
        {
            errors.Add(("parameters", $"A dashboard takes at most {ScreenLimits.ParametersPerDashboard} parameters."));
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters)
        {
            if (ParameterProblem(parameter, seen) is { } problem)
            {
                errors.Add(("parameters", problem));
            }
        }
    }

    private static string? ParameterProblem(ScreenParameterBody? parameter, HashSet<string> seen)
    {
        if (parameter is null)
        {
            return ParameterShapeMessage;
        }

        if (parameter.Name is null || !ParameterNamePattern().IsMatch(parameter.Name))
        {
            return "A parameter name must start with a letter, then letters, digits and underscores, at most 60 characters.";
        }

        if (ReservedParameterNames.Contains(parameter.Name, StringComparer.OrdinalIgnoreCase))
        {
            return $"The parameter name '{parameter.Name}' is reserved.";
        }

        if (!seen.Add(parameter.Name))
        {
            return $"The parameter '{parameter.Name}' appears twice.";
        }

        var who = $"Parameter '{parameter.Name}': ";
        if (parameter.Type != ScreenParameterTypes.Date)
        {
            return $"{who}the type must be 'date'.";
        }

        if (parameter.Label is not null && !ScreenShape.IsPlainText(parameter.Label))
        {
            return $"{who}the label must be {PlainRule}.";
        }

        if (parameter.Default is not null && !IsDay(parameter.Default))
        {
            return $"{who}the default must be a real day written yyyy-MM-dd, in the years 2 to 9998.";
        }

        if (parameter.Choices is { Count: > 0 } || parameter.ChoicesRoute is not null)
        {
            return $"{who}a dashboard parameter takes no choices.";
        }

        return null;
    }

    /// <summary>Whether <paramref name="name"/> is a name a dashboard parameter can have, so a name that is echoed has passed the save rule.</summary>
    public static bool IsParameterName(string? name) => name is not null && ParameterNamePattern().IsMatch(name);

    private static bool IsDay(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
        && AggregateQuery.IsSupportedDay(day);

    /// <summary>The tiles of a body that passed the shape checks, as they are stored.</summary>
    public static List<ScreenTile> Tiles(ScreenBody body) =>
    [
        .. (body.Tiles ?? []).Select(t => new ScreenTile
        {
            Name = t.Name,
            Kind = t.Kind,
            Title = t.Title.Trim(),
            Query = t.Source is null ? t.Query : string.Empty,
            Source = t.Source,
            Settings = t.Settings is { Count: > 0 } ? t.Settings.OrderBy(s => s.Key, StringComparer.Ordinal).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal) : null,
            Measure = t.Measure,
            Unit = t.Unit?.Trim(),
            ChartType = t.ChartType,
            Series = [.. (t.Series ?? []).Select(s => new ScreenTileSeries { Field = s.Field, Label = s.Label?.Trim(), Unit = s.Unit?.Trim() })],
            From = t.From,
            To = t.To,
        }),
    ];

    /// <summary>The parameters of a body that passed the shape checks, as they are stored.</summary>
    public static List<ScreenParameter> Parameters(ScreenBody body) =>
    [
        .. (body.Parameters ?? []).Select(p => new ScreenParameter
        {
            Name = p.Name, Type = p.Type, Label = p.Label?.Trim(), Default = p.Default, Required = p.Required,
        }),
    ];
}
