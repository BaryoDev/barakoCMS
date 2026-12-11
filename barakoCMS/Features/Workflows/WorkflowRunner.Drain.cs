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

    /// <summary>How long one read or write of the drain may take. Apart from the caller's token, so a cancel never stops a write halfway.</summary>
    private static readonly TimeSpan DrainIoBudget = TimeSpan.FromSeconds(10);

    /// <summary>Later than any time a run is given to be due at: a backoff lasts minutes and a wait at most 30 days.</summary>
    private static readonly DateTimeOffset LaterThanAnyDue = new(3000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>What a drain has done so far. Made by the drain and read by nothing else.</summary>
    private sealed class DrainProgress
    {
        public int Attempts;

        public readonly Dictionary<Guid, int> PerRun = [];

        /// <summary>The runs offered and not claimed since the last claim, left out of the next read.</summary>
        public readonly HashSet<Guid> Passed = [];

        /// <summary>Whether the runs passed over were offered a second time, after a pass that claimed nothing.</summary>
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
    /// by the same code, with its attempt cap per step. What differs is what is offered: this reads one tenant's
    /// unfinished runs by name, which the loop does not do for a tenant it never lists, and it ignores backoff
    /// (the claim forgets a retry's wait before it looks), so a failing step is retried at once and stops only at
    /// its cap of <see cref="WorkflowRetryPolicy.MaxAttempts"/> attempts.
    /// </para>
    /// <para>
    /// What a caller may pass. A scratch tenant, which the loop never lists: this is the only thing that runs its
    /// runs. A tenant the loop does list is safe too, because the loop and the drain take a run with the same
    /// claim, which one of them wins and the other is refused, so a run is executed once whoever gets it. Only a
    /// test has a reason to pass one, since a retry then goes out at once to whatever the step calls, up to its cap.
    /// A drain never waits for another worker: a run it holds under a live lease is passed over and reported
    /// unfinished.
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

        var progress = new DrainProgress();
        var stopped = await DrainLoopAsync(store, tenantId, limits, progress, ct, deadline.Token);
        var result = await DrainReportAsync(store, tenantId, slug, stopped, limits, progress);

        logger.LogDebug(
            "Drained workflow runs of tenant {Tenant}: {Attempts} attempts, {Stopped}",
            barakoCMS.Infrastructure.Logging.LogSafe.Value(slug), result.Attempts, result.Stopped);
        return result;
    }

    private async Task<DrainStop> DrainLoopAsync(
        IDocumentStore store, string tenantId, WorkflowDrainLimits limits, DrainProgress progress,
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
                open = await OpenRunsAsync(store, tenantId, progress, io.Token);
            }

            if (progress.Attempts >= limits.MaxAttempts)
            {
                return open.Any(WouldBeTaken) ? DrainStop.AttemptCap : DrainStop.Idle;
            }

            if (await ClaimNextAsync(store, tenantId, open, progress, stop) is not { } claim)
            {
                if (Interrupted(caller, stop) is { } cut)
                {
                    return cut;
                }
                if (progress.Passed.Count == 0 || progress.Confirmed)
                {
                    return DrainStop.Idle;
                }

                // A run that was passed over may have been woken by the pass itself, and the claim says
                // nothing of that. Offered once more, and idle only when none of them is taken.
                progress.Passed.Clear();
                progress.Confirmed = true;
                continue;
            }

            progress.Passed.Clear();
            progress.Confirmed = false;
            await DrainClaimedAsync(store, claim, tenantId, progress, stop);
        }
    }

    private static DrainStop? Interrupted(CancellationToken caller, CancellationToken stop) =>
        caller.IsCancellationRequested ? DrainStop.Cancelled : stop.IsCancellationRequested ? DrainStop.Deadline : null;

    private static CancellationTokenSource DrainIo() => new(DrainIoBudget);

    /// <summary>
    /// The oldest unfinished runs of one tenant, backoff or not, and the parked ones whose deadline has passed.
    /// A parked run that is not due is not offered: the claim has nothing to take from it.
    /// </summary>
    private static async Task<List<WorkflowRun>> OpenRunsAsync(
        IDocumentStore store, string tenantId, DrainProgress progress, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;

        await using var query = store.QuerySession(tenantId);
        var runs = await query.Query<WorkflowRun>()
            .Where(WorkflowExecutors.DueFor(WorkflowExecutors.BuiltIn, LaterThanAnyDue))
            .Where(r => r.Status != RunStatus.Parked || r.NextDueAt <= now)
            .OrderBy(r => r.CreatedAt)
            .Take(CandidatesPerPass + progress.Passed.Count)
            .ToListAsync(ct);

        return runs.Where(r => !progress.Passed.Contains(r.Id)).ToList();
    }

    /// <summary>Whether the claim would take or cancel something of the run once its backoff is forgotten. Changes the copy it is given.</summary>
    private static bool WouldBeTaken(WorkflowRun run)
    {
        ForgetBackoff(run);
        return CanClaim(run);
    }

    /// <summary>A retry's wait, taken off the run as read, so the claim sees every pending attempt and undo as due.</summary>
    private static void ForgetBackoff(WorkflowRun run)
    {
        foreach (var attempt in run.Actions)
        {
            if (attempt.Status == AttemptStatus.Pending)
            {
                attempt.NextAttemptAt = null;
            }
            if (attempt.Compensation is { Status: CompensationStatus.Pending } undo)
            {
                undo.NextAttemptAt = null;
            }
        }
    }

    private async Task<Claim?> ClaimNextAsync(
        IDocumentStore store, string tenantId, List<WorkflowRun> open, DrainProgress progress, CancellationToken stop)
    {
        foreach (var run in open)
        {
            if (stop.IsCancellationRequested)
            {
                return null;
            }

            using var io = DrainIo();
            if (await TryClaimAsync(store, run.Id, tenantId, io.Token, ignoreBackoff: true) is { } claim)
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
