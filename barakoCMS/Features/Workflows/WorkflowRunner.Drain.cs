using barakoCMS.Features.Workflows.Decisions;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows;

/// <summary>The drain: the runs of one named tenant, claimed and executed in process until none is due.</summary>
internal sealed partial class WorkflowRunner
{
    /// <summary>The most parked runs a drain lists. The result says when there were more.</summary>
    internal const int MaxParkedReported = 100;

    /// <summary>The most runs one look passes over before the drain stops with <see cref="DrainStop.Held"/>. Bounds the read.</summary>
    internal const int MaxPassedOver = 200;

    /// <summary>How long one read or write of the drain may take. Apart from the caller's token, so a cancel never stops a write halfway.</summary>
    private static readonly TimeSpan DrainIoBudget = TimeSpan.FromSeconds(10);

    /// <summary>Later than any time a run is given to be due at: a backoff lasts minutes and a wait at most 30 days.</summary>
    private static readonly DateTimeOffset LaterThanAnyDue = new(3000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>What a drain has done so far. Made by the drain and read by nothing else.</summary>
    private sealed class DrainProgress
    {
        public int Attempts;

        public readonly Dictionary<Guid, int> PerRun = [];

        /// <summary>The runs offered and not claimed in this look, left out of the next read.</summary>
        public readonly HashSet<Guid> Passed = [];

        /// <summary>Whether the runs passed over were offered a second time, after a look that claimed nothing.</summary>
        public bool Confirmed;
    }

    /// <summary>
    /// Claims, executes and records the attempts of one tenant's runs until none is due, a bound is reached
    /// or the token is cancelled, and says what happened.
    /// </summary>
    /// <param name="tenant">The tenant's slug, or Marten's own marker for the default partition.</param>
    /// <param name="limits">The cap on attempts and the deadline. Null is <see cref="WorkflowDrainLimits"/> as it is made.</param>
    /// <param name="ct">Stops the drain between attempts and is given to the attempt in flight, which is then released.</param>
    /// <remarks>
    /// <para>
    /// The claim, the execution and the recording are the loop's own methods, so an attempt is claimed under the
    /// same optimistic write, leased the same way, run in a scope made by <c>CreateScopeForTenant</c> and recorded
    /// by the same code, with its attempt cap per step. The drain reads one tenant's unfinished runs by name,
    /// which the loop does not do for a tenant it never lists, and it records under a budget of its own.
    /// </para>
    /// <para>
    /// What a caller may pass. A scratch tenant, which the loop never lists: this is the only thing that runs its
    /// runs, and only there does the drain ignore backoff, so a failing step is retried at once and stops at its cap
    /// of <see cref="WorkflowRetryPolicy.MaxAttempts"/> attempts. Backoff spares an outside service between tries. A
    /// scratch tenant is a throwaway test tenant whose run has to finish inside one call, so its retries do not wait. Any other tenant is drained with the loop's backoff: a retry that is not yet due is not
    /// offered. Such a tenant is safe to pass, because the loop and the drain take a run with the same claim, which
    /// one of them wins and the other is refused, so a run is executed once whoever gets it. Only a test has a
    /// reason to pass one. A drain never waits for another worker: a run it holds under a live lease is passed
    /// over, and the drain ends as <see cref="DrainStop.Held"/> and not Idle when any run was passed over.
    /// </para>
    /// <para>
    /// A parked run is left parked and listed in <see cref="WorkflowDrainResult.Parked"/>, with what it waits
    /// for. The drain moves no time and sends no signal. A wait whose deadline has already passed is not parked
    /// to the claim: it is taken and ends as it would in the loop, by its timeout.
    /// </para>
    /// <para>
    /// Interrupted by the token or the deadline while an attempt is in flight, the attempt's lease is ended on the
    /// spot, so the next drain or the loop takes it over at once under the takeover rule (an action that does not
    /// honour its idempotency key is not run a second time and ends Unknown). A process that dies mid attempt
    /// leaves the lease for its five minutes, as it does for the loop. The deadline and the caller's token are
    /// looked at between attempts, and the attempt in flight is cancelled through its own token, so an action that
    /// ignores its token holds the drain until it returns.
    /// </para>
    /// <para>
    /// A failure of the listing query or of a claim is thrown to the caller. No lease is held between attempts
    /// (an attempt in flight is always inside a method that never throws, and is released on a failure), so the runs
    /// are as the last write left them and the next drain or the loop takes them as usual. A timeout of the drain's
    /// own read or write budget is thrown as an <see cref="OperationCanceledException"/> whether or not the caller
    /// cancelled, so a caller that needs to tell them apart looks at its own token.
    /// </para>
    /// <para>
    /// Every read and write names the tenant. The drain is not run by the hosted loop and shares nothing of its
    /// partition list, so it may run beside the loop and beside another drain, on this instance or another.
    /// </para>
    /// </remarks>
    internal async Task<WorkflowDrainResult> DrainAsync(string tenant, WorkflowDrainLimits? limits = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        limits ??= new WorkflowDrainLimits();
        limits.Validate();

        var slug = TenantScopes.SlugFor(tenant);
        var tenantId = TenantScopes.TenantIdFor(slug);
        var store = services.GetRequiredService<IDocumentStore>();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (limits.Deadline == TimeSpan.Zero)
        {
            deadline.Cancel();
        }
        else
        {
            deadline.CancelAfter(limits.Deadline);
        }

        // Backoff spares an outside service between tries. A scratch tenant is a throwaway test tenant whose run has to
        // finish inside one call, so its retries do not wait. Any other tenant is drained with the loop's own backoff.
        var ignoreBackoff = ScratchTenants.IsScratch(slug);
        var progress = new DrainProgress();
        var stopped = await DrainLoopAsync(store, tenantId, limits, ignoreBackoff, progress, ct, deadline.Token);
        var result = await DrainReportAsync(store, tenantId, slug, stopped, limits, progress);

        logger.LogDebug(
            "Drained workflow runs of tenant {Tenant}: {Attempts} attempts, {Stopped}",
            barakoCMS.Infrastructure.Logging.LogSafe.Value(slug), result.Attempts, result.Stopped);
        return result;
    }

    private async Task<DrainStop> DrainLoopAsync(
        IDocumentStore store, string tenantId, WorkflowDrainLimits limits, bool ignoreBackoff, DrainProgress progress,
        CancellationToken caller, CancellationToken stop)
    {
        while (true)
        {
            if (Interrupted(caller, stop) is { } interrupted)
            {
                return interrupted;
            }

            List<WorkflowRun> open;
            using (var io = DrainIo())
            {
                open = await OpenRunsAsync(store, tenantId, ignoreBackoff, progress, io.Token);
            }

            if (progress.Attempts >= limits.MaxAttempts)
            {
                return open.Any(r => WouldBeTaken(r, ignoreBackoff)) ? DrainStop.AttemptCap : Left(progress);
            }

            if (await ClaimNextAsync(store, tenantId, ignoreBackoff, open, progress, stop) is { } claim)
            {
                progress.Confirmed = false;
                await DrainClaimedAsync(store, claim, tenantId, progress, stop);
                continue;
            }

            if (Interrupted(caller, stop) is { } cut)
            {
                return cut;
            }

            // Every run offered was passed over. Younger ones may be behind them, so read on while the read
            // returns a run not yet passed. Each look adds to Passed, so this ends.
            if (open.Count > 0 && progress.Passed.Count < MaxPassedOver)
            {
                continue;
            }

            if (progress.Passed.Count == 0 || progress.Confirmed || progress.Passed.Count >= MaxPassedOver)
            {
                return Left(progress);
            }

            // A run that was passed over may have been woken by the look itself, and the claim says nothing
            // of that. Offered once more, and left only when none of them is taken.
            progress.Passed.Clear();
            progress.Confirmed = true;
        }
    }

    /// <summary>Idle, or held when a run was passed over and is still there.</summary>
    private static DrainStop Left(DrainProgress progress) => progress.Passed.Count == 0 ? DrainStop.Idle : DrainStop.Held;

    private static DrainStop? Interrupted(CancellationToken caller, CancellationToken stop) =>
        caller.IsCancellationRequested ? DrainStop.Cancelled : stop.IsCancellationRequested ? DrainStop.Deadline : null;

    private static CancellationTokenSource DrainIo() => new(DrainIoBudget);

    /// <summary>
    /// The oldest unfinished runs of one tenant that this drain has not passed over. A scratch drain reads them
    /// whether or not a retry is waiting, since it ignores backoff, and the parked ones whose deadline has passed.
    /// Any other tenant's drain reads what is due now, as the loop does.
    /// </summary>
    private static async Task<List<WorkflowRun>> OpenRunsAsync(
        IDocumentStore store, string tenantId, bool ignoreBackoff, DrainProgress progress, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var until = ignoreBackoff ? LaterThanAnyDue : now;

        await using var query = store.QuerySession(tenantId);
        var runs = await query.Query<WorkflowRun>()
            .Where(WorkflowExecutors.DueFor(WorkflowExecutors.BuiltIn, until))
            .Where(r => r.Status != RunStatus.Parked || r.NextDueAt <= now)
            .OrderBy(r => r.CreatedAt)
            .Take(CandidatesPerPass + progress.Passed.Count)
            .ToListAsync(ct);

        return runs.Where(r => !progress.Passed.Contains(r.Id)).ToList();
    }

    /// <summary>Whether the claim would take or cancel something of the run. Changes the copy it is given.</summary>
    private static bool WouldBeTaken(WorkflowRun run, bool ignoreBackoff)
    {
        if (ignoreBackoff)
        {
            ForgetBackoff(run);
        }

        return CanClaim(run);
    }

    /// <summary>A retry's wait that <see cref="ForgetBackoff"/> took off an attempt or its undo, to put back.</summary>
    private sealed record Forgotten(WorkflowActionAttempt Attempt, bool Retry, DateTimeOffset? RetryAt, bool Undo, DateTimeOffset? UndoAt);

    /// <summary>
    /// A retry's wait, taken off the run as read, so the choice of the next attempt or undo sees every pending one as
    /// due. Only for a scratch tenant, a throwaway test tenant whose run has to finish inside one call, so its retries do not wait.
    /// </summary>
    private static List<Forgotten> ForgetBackoff(WorkflowRun run)
    {
        var forgotten = new List<Forgotten>();
        foreach (var attempt in run.Actions)
        {
            var retry = attempt.Status == AttemptStatus.Pending;
            var undo = attempt.Compensation is { Status: CompensationStatus.Pending };
            if (!retry && !undo)
            {
                continue;
            }

            forgotten.Add(new Forgotten(attempt, retry, attempt.NextAttemptAt, undo, attempt.Compensation?.NextAttemptAt));
            if (retry)
            {
                attempt.NextAttemptAt = null;
            }
            if (undo)
            {
                attempt.Compensation!.NextAttemptAt = null;
            }
        }

        return forgotten;
    }

    /// <summary>
    /// Chooses what <see cref="TryClaimAsync"/> takes next: the attempt, or failing that the undo. A scratch drain
    /// chooses as if no retry were waiting, then puts every wait back except the one of the attempt or undo it
    /// chose, so what is saved is the loop's own record of the run.
    /// </summary>
    private static (WorkflowActionAttempt? Due, WorkflowActionAttempt? Undone) ChooseIgnoringBackoff(WorkflowRun run, bool ignoreBackoff)
    {
        if (!ignoreBackoff)
        {
            return (NextDue(run), null);
        }

        var forgotten = ForgetBackoff(run);
        var due = NextDue(run);
        var undone = due is null && run.NextCompensation(DateTimeOffset.UtcNow) is { Compensation: not null } u ? u : null;

        foreach (var f in forgotten)
        {
            if (f.Retry && f.Attempt != due)
            {
                f.Attempt.NextAttemptAt = f.RetryAt;
            }
            if (f.Undo && f.Attempt != undone)
            {
                f.Attempt.Compensation!.NextAttemptAt = f.UndoAt;
            }
        }

        return (due, undone);
    }

    private async Task<Claim?> ClaimNextAsync(
        IDocumentStore store, string tenantId, bool ignoreBackoff, List<WorkflowRun> open, DrainProgress progress, CancellationToken stop)
    {
        foreach (var run in open)
        {
            if (stop.IsCancellationRequested)
            {
                return null;
            }

            using var io = DrainIo();
            if (await TryClaimAsync(store, run.Id, tenantId, io.Token, ignoreBackoff) is { } claim)
            {
                return claim;
            }

            progress.Passed.Add(run.Id);
        }

        return null;
    }

    private async Task DrainClaimedAsync(
        IDocumentStore store, Claim claim, string tenantId, DrainProgress progress, CancellationToken stop)
    {
        var run = claim.Run;
        progress.PerRun.TryAdd(run.Id, 0);

        if (claim.Attempt is not { } attempt)
        {
            Metrics.Finished(run.Status, tenantId);

            using var io = DrainIo();
            if (claim.Notify)
            {
                await NotifyEndedAsync(store, run, tenantId, io.Token);
            }
            return;
        }

        Metrics.Claimed();
        progress.Attempts++;
        progress.PerRun[run.Id]++;
        await DrainAttemptAsync(store, run, attempt, claim.Undo, tenantId, stop);
    }

    /// <summary>
    /// Executes one claimed attempt and records it. Never throws.
    /// </summary>
    /// <remarks>
    /// The recording has a budget of its own and not the token, so an attempt that finished is recorded
    /// after a cancel. An attempt the token cut short is not recorded as what the cut made of it (a timeout, or a
    /// crash): its lease is ended, and the claim takes it over.
    /// </remarks>
    private async Task DrainAttemptAsync(
        IDocumentStore store, WorkflowRun run, WorkflowActionAttempt attempt, bool undo, string tenantId, CancellationToken stop)
    {
        try
        {
            var outcome = await ExecuteAsync(store, run, attempt, undo, tenantId, stop);

            using var io = DrainIo();
            if (stop.IsCancellationRequested && outcome.Status is AttemptStatus.Failed or AttemptStatus.Unknown)
            {
                await ReleaseAsync(store, run.Id, tenantId, attempt, undo, io.Token);
                return;
            }

            await RecordTwiceAsync(store, run.Id, tenantId, attempt, undo, outcome, io.Token);
        }
        catch (Exception ex)
        {
            if (!(ex is OperationCanceledException && stop.IsCancellationRequested))
            {
                logger.LogError(ex,
                    "The workflow drain failed on run {RunId} action {Ordinal} in tenant {Tenant}",
                    run.Id, attempt.Ordinal, barakoCMS.Infrastructure.Logging.LogSafe.Value(tenantId));
            }

            using var io = DrainIo();
            await ReleaseAsync(store, run.Id, tenantId, attempt, undo, io.Token);
        }
    }

    /// <summary>
    /// Ends the lease of an attempt this node holds, so the next claim takes it over at once. Never throws.
    /// </summary>
    /// <remarks>
    /// Written as the lapse of the lease and nothing else, so the takeover rule decides what happens next: the
    /// lost try is counted, the attempt stops at its cap, and an action that does not honour its key is not run
    /// again.
    /// </remarks>
    private async Task ReleaseAsync(
        IDocumentStore store, Guid runId, string tenantId, WorkflowActionAttempt claimed, bool undo, CancellationToken ct)
    {
        try
        {
            for (var tries = 0; tries < 2; tries++)
            {
                await using var session = store.LightweightSession(tenantId);
                var latest = await session.LoadAsync<WorkflowRun>(runId, ct);
                var attempt = latest?.Actions.FirstOrDefault(a => a.Ordinal == claimed.Ordinal);
                if (attempt is null || !EndLease(attempt, undo))
                {
                    return;
                }

                latest!.Recompute();
                session.Update(latest);

                try
                {
                    await session.SaveChangesAsync(ct);
                    return;
                }
                catch (Exception ex) when (ConcurrencyConflict.Is(ex))
                {
                    // Written in between. Read again, once.
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not end the lease of run {RunId} action {Ordinal}. It lapses by itself", runId, claimed.Ordinal);
        }
    }

    /// <summary>Whether this node held the lease, which is now over.</summary>
    private bool EndLease(WorkflowActionAttempt attempt, bool undo)
    {
        var now = DateTimeOffset.UtcNow;

        if (undo)
        {
            if (attempt.Compensation is not { Status: CompensationStatus.Running } undoing || undoing.LeasedBy != _node)
            {
                return false;
            }

            undoing.LeaseExpiresAt = now;
            return true;
        }

        if (attempt.Status != AttemptStatus.Running || attempt.LeasedBy != _node)
        {
            return false;
        }

        attempt.LeaseExpiresAt = now;
        return true;
    }

    /// <summary>The runs the drain touched as each stands now, and every parked run of the tenant.</summary>
    private static async Task<WorkflowDrainResult> DrainReportAsync(
        IDocumentStore store, string tenantId, string slug, DrainStop stopped, WorkflowDrainLimits limits, DrainProgress progress)
    {
        using var io = DrainIo();
        await using var query = store.QuerySession(tenantId);

        var ids = progress.PerRun.Keys.Concat(progress.Passed).Distinct().ToArray();
        IReadOnlyList<WorkflowRun> touched = ids.Length == 0
            ? []
            : await query.Query<WorkflowRun>().Where(r => r.Id.IsOneOf(ids)).OrderBy(r => r.CreatedAt).ToListAsync(io.Token);

        var parked = await query.Query<WorkflowRun>()
            .Where(r => r.Status == RunStatus.Parked)
            .OrderBy(r => r.CreatedAt)
            .Take(MaxParkedReported + 1)
            .ToListAsync(io.Token);

        return new WorkflowDrainResult(
            slug, stopped, progress.Attempts, limits.MaxAttempts, limits.Deadline,
            [.. touched.Select(r => new DrainedRun(r.Id, r.Status, progress.PerRun.GetValueOrDefault(r.Id)))],
            [.. parked.Take(MaxParkedReported).Select(ParkedOf).OfType<ParkedRun>()],
            parked.Count > MaxParkedReported);
    }

    private static ParkedRun? ParkedOf(WorkflowRun run)
    {
        var step = run.Actions.OrderBy(a => a.Ordinal).FirstOrDefault(a => a.Status == AttemptStatus.Parked);
        if (step?.Wait is not { } wait)
        {
            return null;
        }

        var kind = wait.Kind == WorkflowWait.CallbackKind ? ParkedAs.Callback
            : wait.Kind == DecisionTasks.Kind ? ParkedAs.Decision
            : ParkedAs.Wait;

        return new ParkedRun(run.Id, step.Ordinal, kind, wait.Kind, wait.Key, wait.Deadline);
    }
}
