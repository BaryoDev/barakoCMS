using System.Security.Claims;

namespace barakoCMS.Modules;

/// <summary>
/// A data source a module adds for dashboard tiles. A tile that names it in <c>source</c> carries <c>settings</c>
/// (a map of strings) in place of a saved query.
/// </summary>
/// <remarks>
/// <para>
/// Core decides who may see the dashboard, validates the date parameters, applies the rate limit and the number of
/// fetches that run at once, cuts a table to 100 rows and refuses a chart of more than 100 groups. It does not decide
/// what the caller may read inside the module: the source is installed code, like a workflow action, and must judge
/// <see cref="ScreenTileContext.Caller"/> itself. A screen is not access control.
/// </para>
/// <para>
/// An instance is made for each call, so a constructor may take any service. <see cref="Validate"/> gets one made from
/// the request's services. <see cref="ComputeAsync"/> gets one made from a scope of its own, which lasts until the
/// task ends (even after the caller was answered), so a service it uses is not disposed with the request. An instance
/// that implements <see cref="IDisposable"/> or <see cref="IAsyncDisposable"/> is disposed after the call. A source
/// that throws, returns a shape the tile's kind cannot draw, or takes longer than 30 seconds (the token it is handed
/// is cancelled then) answers the caller with a fixed sentence and no text of its own.
/// </para>
/// <para>
/// <c>settings</c> are written by a holder of <c>manage_screens</c>, who can read them back in the manager view and in a
/// config export, so they are not a place for a key or a password.
/// </para>
/// </remarks>
public interface IScreenTileSource
{
    /// <summary>
    /// Checks the settings a tile is saved with. Called when a dashboard is saved or planned, with at most 20 entries
    /// of at most 4 KB in all. Return one sentence for each problem, and an empty list when the tile is fine.
    /// </summary>
    IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> settings, ScreenTileShapeInfo shape);

    /// <summary>Answers the figures of a tile for the caller in <paramref name="context"/>.</summary>
    Task<ScreenTileData> ComputeAsync(ScreenTileContext context, CancellationToken ct);
}

/// <summary>What a tile asks of its source, so <see cref="IScreenTileSource.Validate"/> can refuse a tile it cannot answer.</summary>
/// <param name="Kind"><c>number</c>, <c>table</c> or <c>chart</c>.</param>
/// <param name="Measure">A number tile: the name of the measure column that holds the figure.</param>
/// <param name="ChartType">A chart tile: <c>line</c>, <c>bar</c>, <c>pie</c> or <c>donut</c>.</param>
/// <param name="Series">A chart tile: the names of the measure columns it draws.</param>
/// <param name="BindsFrom">Whether the tile binds a dashboard parameter to the start of its range.</param>
/// <param name="BindsTo">Whether the tile binds a dashboard parameter to the end of its range.</param>
public sealed record ScreenTileShapeInfo(
    string Kind, string? Measure, string? ChartType, IReadOnlyList<string> Series, bool BindsFrom, bool BindsTo);

/// <summary>Who asked and with what: the caller, the tenant they are signed in to, the tile's settings and the days its parameters hold.</summary>
/// <param name="Caller">The signed-in caller of the request. The source runs as this caller, never as a service.</param>
/// <param name="Tenant">The slug of the caller's tenant, the only one the request reaches.</param>
/// <param name="Settings">The tile's saved settings.</param>
/// <param name="From">The day the tile's <c>from</c> parameter holds, or null when the tile binds none or the parameter has no value.</param>
/// <param name="To">The day the tile's <c>to</c> parameter holds, or null as for <paramref name="From"/>.</param>
public sealed record ScreenTileContext(
    ClaimsPrincipal Caller, string Tenant, IReadOnlyDictionary<string, string> Settings, DateOnly? From, DateOnly? To);

/// <summary>
/// The figures of a tile, in the shape a saved aggregate query answers: rows keyed by column, totals keyed by measure,
/// and the column names in order. A value is null, text, a boolean, a number, a date or time, or a GUID.
/// </summary>
/// <param name="Rows">One row for each group. A number tile has none or one with no group columns.</param>
/// <param name="Totals">Each measure over the whole set.</param>
/// <param name="GroupColumns">The names of the group columns. A chart has one, a number tile none.</param>
/// <param name="MeasureColumns">The names of the measure columns, which the tile's <c>measure</c> and <c>series</c> name.</param>
public sealed record ScreenTileData(
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    IReadOnlyDictionary<string, object?> Totals,
    IReadOnlyList<string> GroupColumns,
    IReadOnlyList<string> MeasureColumns);
