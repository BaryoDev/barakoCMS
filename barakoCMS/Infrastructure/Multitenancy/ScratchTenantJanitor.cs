using barakoCMS.Infrastructure.Services;
using Marten;

namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>What one janitor pass found and did, by ledger row.</summary>
/// <param name="Examined">Ledger rows that were due: past their lease, or marked for cleaning.</param>
/// <param name="Cleaned">Rows whose slug was emptied, and whose ledger row is gone.</param>
/// <param name="Left">Rows whose slug still holds data, or whose clean up ran out of time. They stay in the ledger.</param>
/// <param name="Skipped">Rows another session holds the lease of, or that went before the pass reached them.</param>
/// <param name="Refused">Rows whose slug is not a scratch tenant's, or is a registered tenant's. Nothing under the slug was touched, and the ledger row was removed.</param>
/// <param name="Failed">Rows whose clean up threw. They stay in the ledger.</param>
internal sealed record ScratchJanitorPass(int Examined, int Cleaned, int Left, int Skipped, int Refused, int Failed);

/// <summary>
/// Finishes the clean up of scratch tenants a run did not finish: the host died, the run's own clean up
/// failed or ran out of time. One pass when the host starts, then one every <see cref="ScratchOptions.JanitorInterval"/>.
/// </summary>
/// <remarks>
/// A deployment that never starts a scratch run has an empty ledger, and a pass is one bounded read of it.
/// A row is cleaned under the slug's advisory lease, so two instances never clean one slug together, and
/// never while its run holds the lease. Cleaning goes through <see cref="ScratchCleaner"/>, which refuses a
/// slug that is not a scratch slug, so a wrong ledger row cannot make this touch a tenant's data.
/// A failure on one row is logged and the next row is still tried.
///
/// A row that a pass does not finish is logged with its slug and the sources that still hold rows (never what a
/// row holds), and the pass is counted on the ledger row. When the count reaches
/// <see cref="ScratchOptions.StuckAfterPasses"/> one error is logged, and the row is still tried every pass. It
/// holds no live work, so from then on it takes no place in the cap and stops no run of its tenant, and
/// <see cref="ScratchMetrics"/> counts it until it is cleaned or removed by hand (docs/configuration.md says how).
/// </remarks>
internal sealed class ScratchTenantJanitor(
    IDocumentStore store,
    ScratchCleaner cleaner,
    ScratchOptions options,
    TimeProvider clock,
    ILogger<ScratchTenantJanitor> logger,
    ScratchMetrics? metrics = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await TickAsync(stoppingToken);
                await Task.Delay(options.JanitorInterval, clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private int _failureLogged;

    /// <summary>One pass that throws only when the host is stopping. Any other failure is logged, and the next pass runs.</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        try
        {
            var pass = await PassAsync(ct);
            await MeasureAsync(ct);
            if (pass.Examined > 0)
            {
                logger.LogInformation(
                    "Scratch tenant janitor: {Cleaned} cleaned, {Left} left, {Skipped} skipped, {Refused} refused, {Failed} failed",
                    pass.Cleaned, pass.Left, pass.Skipped, pass.Refused, pass.Failed);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Without the table (the migration has not run) every pass fails the same way: say so once, then keep quiet.
            // Any other failure is an error every time.
            var logged = ex is Npgsql.PostgresException { SqlState: "42P01" } && Interlocked.Exchange(ref _failureLogged, 1) == 1;
            logger.Log(
                logged ? LogLevel.Debug : LogLevel.Error, ex, "The scratch tenant janitor failed; it runs again in {Interval}", options.JanitorInterval);
        }
    }

    /// <summary>Sets the gauges from one read of the ledger, which holds a row for each run that is going and each that is not yet clean.</summary>
    private async Task MeasureAsync(CancellationToken ct)
    {
        if (metrics is null)
        {
            return;
        }

        await using var read = store.QuerySession();
        var ledger = await read.Query<ScratchRun>().Select(r => r.FailedPasses).ToListAsync(ct);
        metrics.Measured(ledger, options.StuckAfterPasses);
    }

    /// <summary>
    /// One pass over the ledger rows that are due, at most <see cref="ScratchOptions.JanitorBatch"/> of them. The rows that
    /// have failed the fewest passes come first, so a row that is not stuck is tried every pass however many stuck rows there are.
    /// </summary>
    public async Task<ScratchJanitorPass> PassAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        IReadOnlyList<ScratchRun> due;
        await using (var read = store.QuerySession())
        {
            due = await read.Query<ScratchRun>()
                .Where(r => r.State == ScratchRunState.Cleaning || r.LeaseUntil < now)
                .OrderBy(r => r.FailedPasses)
                .ThenBy(r => r.LeaseUntil)
                .Take(options.JanitorBatch)
                .ToListAsync(ct);
        }

        int cleaned = 0, left = 0, skipped = 0, refused = 0, failed = 0;
        foreach (var row in due)
        {
            try
            {
                switch (await CleanOneAsync(row, ct))
                {
                    case Outcome.Cleaned: cleaned++; break;
                    case Outcome.Left: left++; break;
                    case Outcome.Skipped: skipped++; break;
                    case Outcome.Failed: failed++; break;
                    default: refused++; break;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Before the slug's lease was held, or after it went: the row is not counted, the next pass tries it again.
                failed++;
                logger.LogError(ex, "Cleaning scratch tenant {Slug} failed; the other rows are still tried", row.Slug);
            }
        }

        return new(due.Count, cleaned, left, skipped, refused, failed);
    }

    private enum Outcome { Cleaned, Left, Skipped, Refused, Failed }

    private async Task<Outcome> CleanOneAsync(ScratchRun row, CancellationToken ct)
    {
        if (!ScratchTenants.IsScratch(row.Slug))
        {
            await RefuseAsync(row, ct);
            return Outcome.Refused;
        }

        await using var lease = await AdvisoryLease.AcquireAsync(store, ScratchLocks.ForSlug(row.Slug), ct);
        if (lease is null || !await StillDueAsync(row.Id, ct))
        {
            return Outcome.Skipped;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ScratchOptions.CleanupBudget);
        ScratchCleanResult result;
        try
        {
            result = await cleaner.CleanAsync(row.Slug, budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Cleaning scratch tenant {Slug} ran out of its {Budget} budget; the next pass goes on", row.Slug, ScratchOptions.CleanupBudget);
            await RecordFailedPassAsync(row, ["ran out of time"], ct);
            return Outcome.Left;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Counted while the lease is held, so two hosts never both read the same count and write the next.
            logger.LogError(ex, "Cleaning scratch tenant {Slug} failed; the other rows are still tried", row.Slug);
            await RecordFailedPassAsync(row, [$"failed with {ex.GetType().Name}"], ct);
            return Outcome.Failed;
        }

        switch (result.Kind)
        {
            case ScratchCleanKind.Cleaned:
                await DeleteLedgerRowAsync(row.Id, ct);
                return Outcome.Cleaned;
            case ScratchCleanKind.Incomplete:
                logger.LogWarning(
                    "Scratch tenant {Slug} still holds rows or cannot be checked in: {Sources}",
                    row.Slug, string.Join(", ", result.Remaining));
                await RecordFailedPassAsync(row, result.Remaining, ct);
                return Outcome.Left;
            case ScratchCleanKind.NoLedgerRow:
                return Outcome.Skipped;
            default:
                await RefuseAsync(row, ct);
                return Outcome.Refused;
        }
    }

    /// <summary>Read again under the lease: another instance may have cleaned the row, or the run may have ended, since the pass read it.</summary>
    private async Task<bool> StillDueAsync(Guid id, CancellationToken ct)
    {
        await using var read = store.QuerySession();
        return await read.LoadAsync<ScratchRun>(id, ct) is { } current
            && (current.State == ScratchRunState.Cleaning || current.LeaseUntil < clock.GetUtcNow());
    }

    /// <summary>Counts a pass that did not finish the row, and logs one error when the count reaches the bound. Best effort: it never throws.</summary>
    private async Task RecordFailedPassAsync(ScratchRun row, IReadOnlyList<string> sources, CancellationToken ct)
    {
        try
        {
            await using var session = store.LightweightSession();
            if (await session.LoadAsync<ScratchRun>(row.Id, ct) is not { } current)
            {
                return;
            }

            current.FailedPasses++;
            session.Store(current);
            await session.SaveChangesAsync(ct);

            if (current.FailedPasses == options.StuckAfterPasses)
            {
                logger.LogError(
                    "Scratch tenant {Slug} has not been cleaned in {Passes} janitor passes (started {StartedAt}). Sources that still hold rows or cannot be checked: {Sources}. "
                    + "It is tried again every pass. See Config:Tests in docs/configuration.md for what to do with a slug that never cleans",
                    current.Slug, current.FailedPasses, current.StartedAt, string.Join(", ", sources));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Counting a failed pass of scratch tenant {Slug} failed", row.Slug);
        }
    }

    private async Task RefuseAsync(ScratchRun row, CancellationToken ct)
    {
        logger.LogError(
            "The scratch run ledger names {Slug}, which is not a scratch tenant's slug or is a registered tenant's. Nothing under it was touched, and the ledger row is removed",
            row.Slug);
        await DeleteLedgerRowAsync(row.Id, ct);
    }

    private async Task DeleteLedgerRowAsync(Guid id, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        session.Delete<ScratchRun>(id);
        await session.SaveChangesAsync(ct);
    }
}
