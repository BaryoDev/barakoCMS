namespace barakoCMS.Features.Screens;

/// <summary>A stored tile or parameter as a config document writes it, the body a save takes.</summary>
internal static class ScreenDashboardDocument
{
    public static ScreenTileBody TileOf(ScreenTile tile) => new()
    {
        Name = tile.Name,
        Kind = tile.Kind,
        Title = tile.Title,
        Query = tile.Source is null ? tile.Query : null!,
        Source = tile.Source,
        Settings = tile.Settings is { Count: > 0 } ? new Dictionary<string, string>(tile.Settings, StringComparer.Ordinal) : null,
        Measure = tile.Measure,
        Unit = tile.Unit,
        ChartType = tile.ChartType,
        Series = tile.Series.Count == 0
            ? null
            : [.. tile.Series.Select(s => new ScreenSeriesBody { Field = s.Field, Label = s.Label, Unit = s.Unit })],
        From = tile.From,
        To = tile.To,
    };

    public static ScreenParameterBody ParameterOf(ScreenParameter parameter) => new()
    {
        Name = parameter.Name,
        Type = parameter.Type,
        Label = parameter.Label,
        Default = parameter.Default,
        Required = parameter.Required,
    };
}
