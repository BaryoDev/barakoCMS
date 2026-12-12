using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using barakoCMS.Features.Queries.Run;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Modules;

namespace barakoCMS.Features.Screens.Tile;

/// <summary>What a module tile's run came to: the answer, or the status and the fixed sentence to send in its place.</summary>
internal sealed record TileOutcome(Response? Answer, int Status, string? Message)
{
    public static TileOutcome Of(Response answer) => new(answer, 200, null);

    /// <summary>Every fault of the source, whatever it was, so the answer says nothing the source wrote.</summary>
    public static readonly TileOutcome Failed = new(null, 500, TileMessages.SourceFailed);

    public static readonly TileOutcome Unavailable = new(null, 403, TileMessages.Unavailable);

    public static TileOutcome Capacity(string refusal) => new(null, 400, TileMessages.Capacity(refusal));
}

/// <summary>
/// Asks a module's tile source for the figures of one tile, as the caller, and holds what comes back to the answer a
/// presentation kind draws. Whatever a source does wrong (throw, return the wrong shape, take too long) is answered with
/// a sentence core wrote, so the caller never reads text a module produced.
/// </summary>
internal sealed partial class ModuleTileRun(
    ScreenTileSources sources, ScreenTileSourceLimits limits, TenantContext tenant, IServiceProvider services, ILogger<ModuleTileRun> log)
{
    private const int ColumnsMax = 24;

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,63}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ColumnPattern();

    /// <summary>
    /// Runs the tile's source for the caller. <paramref name="hold"/> keeps the fetch's place under the cap until the source has
    /// really ended, and <paramref name="aborted"/> is cancelled when the caller leaves, which the source is told through its token.
    /// </summary>
    public async Task<TileOutcome> RunAsync(
        ScreenTile tile, TileDates dates, ClaimsPrincipal caller, TileHold hold, CancellationToken aborted)
    {
        if (dates.Broken || !sources.IsInstalled(tile.Source!))
        {
            return TileOutcome.Unavailable;
        }

        ScreenTileData? data;
        try
        {
            data = await Start(tile, dates, caller, hold, aborted).WaitAsync(limits.Timeout, aborted);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            return TileOutcome.Capacity($"The tile took longer than {Math.Ceiling(limits.Timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture)} seconds.");
        }
        catch (Exception e)
        {
            // The type only: what a module wrote in the message may hold what the caller must not read.
            log.LogWarning("The tile source {Source} failed with {Exception}", tile.Source, e.GetType().Name);
            return TileOutcome.Failed;
        }

        return Answer(tile, data);
    }

    /// <summary>
    /// Starts the source on the thread pool, so one that blocks before its first await still meets the timeout, with a scope of its
    /// own, so a service it uses is not disposed with the request while it runs. The scope, the token and the fetch's place under
    /// the cap are all given up when the source's task ends and not before, however long after the answer that is.
    /// </summary>
    private Task<ScreenTileData> Start(ScreenTile tile, TileDates dates, ClaimsPrincipal caller, TileHold hold, CancellationToken aborted)
    {
        var scope = services.CreateScopeForTenant(tenant.Slug);
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cancel.CancelAfter(limits.Timeout);
        var settings = new Dictionary<string, string>(tile.Settings ?? [], StringComparer.Ordinal);
        var context = new ScreenTileContext(caller, tenant.Slug, settings, Day(dates.From), Day(dates.To));

        var running = Task.Run(async () =>
        {
            var source = scope.ServiceProvider.GetRequiredService<ScreenTileSources>().Create(tile.Source!)
                ?? throw new InvalidOperationException("The tile source is not installed.");
            return await source.ComputeAsync(context, cancel.Token);
        });

        // Reading the exception marks a late fault as seen, so a source that fails after the answer does not surface as an unobserved one.
        hold.Hold(running.ContinueWith(
            finished =>
            {
                _ = finished.Exception;
                cancel.Dispose();
                scope.Dispose();
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
        return running;
    }

    private static DateOnly? Day(string? text) =>
        text is null ? null : DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private TileOutcome Answer(ScreenTile tile, ScreenTileData? data)
    {
        if (!Fits(tile, data))
        {
            log.LogWarning("The tile source {Source} answered a shape the {Kind} tile cannot draw", tile.Source, tile.Kind);
            return TileOutcome.Failed;
        }

        if (data!.Rows.Count > ScreenLimits.TileSourceRows)
        {
            return TileOutcome.Capacity($"The tile makes more than {ScreenLimits.TileSourceRows} groups.");
        }

        var result = new AggregateResult([.. data.Rows.Select(r => new Dictionary<string, object?>(r))], new Dictionary<string, object?>(data.Totals), null)
        {
            GroupColumns = [.. data.GroupColumns],
            MeasureColumns = [.. data.MeasureColumns],
        };

        return TileAnswer.Of(tile, result) is { } answer ? TileOutcome.Of(answer) : new TileOutcome(null, 400, TileMessages.TooManyGroups);
    }

    /// <summary>Whether the answer is the shape of the tile's kind: columns that are named, rows and totals that use only them, and values that are plain.</summary>
    private static bool Fits(ScreenTile tile, ScreenTileData? data)
    {
        if (data?.Rows is null || data.Totals is null || data.GroupColumns is null || data.MeasureColumns is null)
        {
            return false;
        }

        var columns = data.GroupColumns.Concat(data.MeasureColumns).ToList();
        if (columns.Count > ColumnsMax || columns.Any(c => c is null || !ColumnPattern().IsMatch(c)) || columns.Distinct(StringComparer.Ordinal).Count() != columns.Count)
        {
            return false;
        }

        var known = columns.ToHashSet(StringComparer.Ordinal);
        var plain = data.Rows.All(r => r is not null && r.Keys.All(known.Contains) && r.Values.All(IsPlain))
            && data.Totals.Keys.All(known.Contains) && data.Totals.Values.All(IsPlain);
        return plain && KindFits(tile, data);
    }

    private static bool KindFits(ScreenTile tile, ScreenTileData data) => tile.Kind switch
    {
        ScreenTileKinds.Number => data.GroupColumns.Count == 0 && tile.Measure is not null && data.MeasureColumns.Contains(tile.Measure),
        ScreenTileKinds.Chart => data.GroupColumns.Count == 1 && tile.Series.All(s => data.MeasureColumns.Contains(s.Field)),
        _ => true,
    };

    private static bool IsPlain(object? value) =>
        value is null or string or bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double
            or decimal or DateTime or DateTimeOffset or DateOnly or TimeOnly or Guid;
}
