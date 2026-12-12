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
    ScreenTileSources sources, ScreenTileSourceLimits limits, ScreenTileStrays strays, TenantContext tenant,
    IServiceProvider services, ILogger<ModuleTileRun> log)
{
    private const int ColumnsMax = 24;

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,63}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ColumnPattern();

    /// <summary>One run of a source: its task, and what has to be given up when the task ends, which may be long after the answer.</summary>
    private sealed class SourceRun(
        string name, ScreenTileStrays.Stray stray, CancellationTokenSource cancel, CancellationTokenSource limit, IServiceScope scope, ILogger log)
    {
        private readonly TaskCompletionSource _placeFree = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Done when the source has ended or its limit has passed, whichever comes first: the fetch's place under the cap is held until then.</summary>
        public Task PlaceFree => _placeFree.Task;

        /// <summary>The source's limit has passed: the run is a stray if it is still going, and no longer holds a place.</summary>
        public void PastLimit()
        {
            GaveUp();
            _placeFree.TrySetResult();
        }

        public Task<ScreenTileData> Task { get; set; } = System.Threading.Tasks.Task.FromResult<ScreenTileData>(null!);

        /// <summary>True once the timeout (and not the caller leaving, or the source's own timeout) has cancelled the source's token.</summary>
        public bool TimedOut => cancel.IsCancellationRequested;

        /// <summary>The task is past the source's limit and still going: it is a stray until it ends. A caller that left early does not make it one.</summary>
        public void GaveUp() => stray.GaveUp();

        /// <summary>Reads a late fault so it is seen, counts the stray off, and gives up the token and the scope, whatever each throws.</summary>
        public async Task EndedAsync(Task finished)
        {
            _ = finished.Exception;
            _placeFree.TrySetResult();
            try
            {
                limit.Dispose();
                cancel.Dispose();
                if (scope is IAsyncDisposable async)
                {
                    await async.DisposeAsync();
                }
                else
                {
                    scope.Dispose();
                }
            }
            catch (Exception e)
            {
                log.LogWarning("The scope of the tile source {Source} did not close cleanly: {Exception}", name, e.GetType().Name);
            }
            finally
            {
                stray.Ended();
            }
        }
    }

    /// <summary>
    /// Runs the tile's source for the caller. <paramref name="aborted"/> is cancelled when the caller leaves, which the source
    /// is told through its token. The caller is answered at the timeout whether or not the source has ended; a source that is
    /// still going past its limit counts as a stray, and a tenant or a host with too many of them is refused the source until one ends.
    /// </summary>
    public async Task<TileOutcome> RunAsync(ScreenTile tile, TileDates dates, ClaimsPrincipal caller, TileHold hold, CancellationToken aborted)
    {
        var name = tile.Source!;
        if (dates.Broken || !sources.IsInstalled(name))
        {
            return TileOutcome.Unavailable;
        }

        if (strays.Full(name, tenant.Slug))
        {
            if (strays.ShouldWarn(name))
            {
                log.LogWarning("The tile source {Source} has {Count} runs that have not ended and is not started again until one does", name, strays.Count(name, tenant.Slug));
            }

            return TileOutcome.Failed;
        }

        SourceRun? run = null;
        try
        {
            run = Start(tile, dates, caller, aborted);
            hold.Hold(run.PlaceFree);
            return Answer(tile, await run.Task.WaitAsync(limits.Timeout, aborted));
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            return Fault(tile, run, e);
        }
    }

    /// <summary>
    /// The answer to a fault. Only the tile's own time limit is a timeout: the wait that ran out while the task still went on, or
    /// the source stopping at the token the limit cancelled. A timeout or cancellation the source raised for its own reasons
    /// (its client, its database) is a failure of the source, as any other throw is.
    /// </summary>
    private TileOutcome Fault(ScreenTile tile, SourceRun? run, Exception e)
    {
        if (run is not null && ((e is TimeoutException && (run.TimedOut || !run.Task.IsCompleted)) || (e is OperationCanceledException && run.TimedOut)))
        {
            run.PastLimit();
            return TileOutcome.Capacity($"The tile took longer than {Math.Ceiling(limits.Timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture)} seconds.");
        }

        // The type only: what a module wrote in the message may hold what the caller must not read.
        log.LogWarning("The tile source {Source} failed with {Exception}", tile.Source, e.GetType().Name);
        return TileOutcome.Failed;
    }

    /// <summary>
    /// Starts the source on the thread pool, so one that blocks before its first await still meets the timeout, with a scope of its
    /// own, so a service it uses is not disposed with the request while it runs. The instance, the scope and the token are given
    /// up when the source's task ends and not before, however long after the answer that is.
    /// </summary>
    private SourceRun Start(ScreenTile tile, TileDates dates, ClaimsPrincipal caller, CancellationToken aborted)
    {
        var scope = services.CreateScopeForTenant(tenant.Slug);
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cancel.CancelAfter(limits.Timeout);
        var settings = new Dictionary<string, string>(tile.Settings ?? [], StringComparer.Ordinal);
        var context = new ScreenTileContext(caller, tenant.Slug, settings, Day(dates.From), Day(dates.To));
        var limit = new CancellationTokenSource(limits.Timeout);
        var run = new SourceRun(tile.Source!, strays.Begin(tile.Source!, tenant.Slug), cancel, limit, scope, log);
        limit.Token.Register(run.PastLimit);

        run.Task = Task.Run(async () =>
        {
            var source = scope.ServiceProvider.GetRequiredService<ScreenTileSources>().Create(tile.Source!)
                ?? throw new InvalidOperationException("The tile source is not installed.");
            try
            {
                return await source.ComputeAsync(context, cancel.Token);
            }
            finally
            {
                await ScreenTileSources.ReleaseAsync(source, log);
            }
        });

        _ = run.Task.ContinueWith(run.EndedAsync, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return run;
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
        ScreenTileKinds.Number => data.GroupColumns.Count == 0 && tile.Measure is not null
            && data.MeasureColumns.Contains(tile.Measure) && data.Totals.ContainsKey(tile.Measure),
        ScreenTileKinds.Chart => data.GroupColumns.Count == 1 && tile.Series.All(s => data.MeasureColumns.Contains(s.Field)),
        _ => true,
    };

    /// <summary>A value the answer can be written with: a number that is a number (not NaN or infinity, which JSON has no text for), text, a day or an id.</summary>
    private static bool IsPlain(object? value) => value switch
    {
        double d => double.IsFinite(d),
        float f => float.IsFinite(f),
        null or string or bool or sbyte or byte or short or ushort or int or uint or long or ulong or decimal
            or DateTime or DateTimeOffset or DateOnly or TimeOnly or Guid => true,
        _ => false,
    };
}
