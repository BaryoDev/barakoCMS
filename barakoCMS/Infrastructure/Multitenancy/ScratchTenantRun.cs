using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Erasure;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>Whether a run was let start, and why not.</summary>
internal enum ScratchAdmission
{
    Admitted,

    /// <summary>A run for the same real tenant is in the ledger, running or being cleaned.</summary>
    TenantBusy,

    /// <summary>The ledger holds as many runs as <see cref="ScratchOptions.MaxRunning"/> allows, or the admission lock could not be taken in time.</summary>
    DeploymentBusy,

    /// <summary>
    /// The ledger holds <see cref="ScratchOptions.JanitorBatch"/> rows, stuck ones included. Retrying does not help until the janitor
    /// has cleaned some of them, or an operator has looked at them.
    /// </summary>
    LedgerFull,

    /// <summary>
    /// The host cannot promise that a clean up removes everything a run could write (a place the tenant erase would refuse on,
    /// such as a file store that cannot erase a tenant's files, or a pooler it was told to refuse), or it runs
    /// <c>Erasure:Mode=None</c>, so nothing was written. <see cref="ScratchRunResult{T}.Reason"/> says what.
    /// </summary>
    Unsupported,

    /// <summary>
    /// A seam that sends (email, SMS, connectors, files) would not be captured in the run's scope, such as one the host
    /// registered as a singleton or after <c>AddBarakoCMS</c>. Nothing was written, and
    /// <see cref="ScratchRunResult{T}.Reason"/> names each seam.
    /// </summary>
    NotCapturing,
}

/// <param name="Admission">Whether the delegate ran.</param>
/// <param name="Value">What the delegate returned, when it ran.</param>
/// <param name="Cleaned">True when every row was removed and the ledger row is gone. False leaves it for the janitor.</param>
/// <param name="Reason">Why the run was not admitted, when <see cref="ScratchAdmission.Unsupported"/> or <see cref="ScratchAdmission.NotCapturing"/>.</param>
internal sealed record ScratchRunResult<T>(ScratchAdmission Admission, T? Value, bool Cleaned, string? Reason = null);

/// <summary>What a run's delegate is given: the scratch slug and a scope whose sessions all name it.</summary>
internal sealed record ScratchScope(string Slug, IServiceProvider Services);

/// <summary>
/// Runs a delegate in a scope for a new scratch tenant and removes everything the tenant wrote, however
/// the delegate ends.
/// </summary>
/// <remarks>
/// In order: admit the run (one for each real tenant, at most <see cref="ScratchOptions.MaxRunning"/> on the
/// deployment, counted from the ledger under a short lock; a row that has failed <see cref="ScratchOptions.StuckAfterPasses"/>
/// janitor passes is not counted, since it holds no live work), commit the ledger row, take the slug's
/// lease, and only then open a scope under the slug. The delegate gets the run timeout. In <c>finally</c>,
/// with no caller token and a bounded time, <see cref="ScratchCleaner"/> removes the rows, and the ledger
/// row goes only when a recount finds none. A clean up that fails or runs out of time leaves the row for
/// <see cref="ScratchTenantJanitor"/>, and so does a host that dies. This never writes under a real
/// tenant's slug: the scratch slug is made here, and the cleaner refuses any other.
///
/// No run is admitted while <see cref="OutboundCaptureCheck"/> names a seam that would send from the run's scope. The check
/// runs for each run, before anything is written, so a host that changed since it started is read as it is. While the
/// run is open, <see cref="OutboundCaptureRegistry"/> holds one capture for its slug, shared by every scope the run opens
/// and removed in <c>finally</c>. The delegate also runs with <see cref="ScratchRunMark"/> armed for the slug, so an HTTP
/// request any work it starts makes is captured, and the mark is put back when it ends.
///
/// No run is admitted under <c>Erasure:Mode=None</c>: that mode has no erasure path, and a clean up deletes what a run
/// wrote, its events included. The cleaner does not read the mode, so a ledger row written before the mode changed is
/// still cleaned.
///
/// The delegate has to honour the token it is given. The timeout only signals: a delegate that never returns holds
/// its lease, its ledger row and its place in the cap, and nothing here can stop it. Its lease is a session lock
/// on its own connection, and nothing tells this the database dropped it, so a delegate that runs on well past its
/// token can be cleaned under by the janitor once the ledger lease has passed.
/// </remarks>
internal sealed class ScratchTenantRun(
    IDocumentStore store,
    IServiceProvider services,
    ScratchCleaner cleaner,
    ScratchOptions options,
    ErasureOptions erasure,
    TimeProvider clock,
    ILogger<ScratchTenantRun> logger,
    IConfiguration? configuration = null,
    OutboundCaptureCheck? sendersCheck = null)
{
    private static readonly TimeSpan AdmitRetry = TimeSpan.FromMilliseconds(25);

    private readonly OutboundCaptureRegistry? captures = services.GetService(typeof(OutboundCaptureRegistry)) as OutboundCaptureRegistry;
    private readonly OutboundCaptureCheck senders = sendersCheck ?? new OutboundCaptureCheck(services);

    /// <summary>How long a request waits for the admission lock before it is told the deployment is busy.</summary>
    internal TimeSpan AdmitWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Tests only: runs each time the admission lock was held by another request, so a test can tell a request is waiting on it.</summary>
    internal Action? WhileWaitingForLock { get; set; }

    /// <summary>Tests only: runs between counting the ledger and writing the new row, still holding the admission lock.</summary>
    internal Func<Task>? BetweenCountAndWrite { get; set; }

    /// <param name="realTenant">The tenant the run is for. A scratch slug, or a slug that is not a handle, is refused.</param>
    /// <param name="startedBy">The person who started it, for the ledger.</param>
    /// <param name="body">What to run, with the scratch slug and a scope for it.</param>
    /// <param name="ct">Stops the run. Clean up still happens.</param>
    /// <exception cref="ArgumentException"><paramref name="realTenant"/> is a scratch slug or not a tenant's.</exception>
    public async Task<ScratchRunResult<T>> RunAsync<T>(
        string realTenant, Guid? startedBy, Func<ScratchScope, CancellationToken, Task<T>> body, CancellationToken ct)
    {
        if (ScratchTenants.IsScratch(realTenant) || (realTenant != Tenant.DefaultSlug && !TenantHandles.IsValidHandle(realTenant)))
        {
            throw new ArgumentException($"'{realTenant}' is not a real tenant's slug.", nameof(realTenant));
        }

        if (UncapturedSeams() is { } uncaptured)
        {
            return new(ScratchAdmission.NotCapturing, default, false, uncaptured);
        }

        if (erasure.Mode == ErasureMode.None)
        {
            return new(ScratchAdmission.Unsupported, default, false, NoErasureReason);
        }

        // Before anything is written: a recount of zero cannot be believed when a place that can hold rows is unknown.
        if (cleaner.UnknownPlaces(realTenant) is { Count: > 0 } unknown)
        {
            return new(ScratchAdmission.Unsupported, default, false,
                "A clean up could not be shown complete here, because a place that can hold a tenant's rows is unknown: " + string.Join("; ", unknown) + ".");
        }

        var (admission, run) = await AdmitAsync(realTenant, startedBy, ct);
        if (run is null)
        {
            return new(admission, default, false, admission == ScratchAdmission.Unsupported ? PoolerReason : null);
        }

        var cleaned = false;
        T value;
        AdvisoryLease? lease = null;
        try
        {
            lease = await AdvisoryLease.AcquireAsync(store, ScratchLocks.ForSlug(run.Slug), ct)
                ?? throw new InvalidOperationException($"The lease of the new scratch tenant {run.Slug} is held by another session.");
            if (lease.PoolerSuspected)
            {
                AdvisoryLease.ReportPooler(logger, ScratchLocks.ForSlug(run.Slug));
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.RunTimeout);
            captures?.Begin(run.Slug);
            using var scope = services.CreateScopeForTenant(run.Slug);
            using var armed = ScratchRunMark.Arm(run.Slug);
            value = await body(new ScratchScope(run.Slug, scope.ServiceProvider), timeout.Token);
        }
        finally
        {
            try
            {
                cleaned = await FinishAsync(run, lease);
            }
            finally
            {
                captures?.End(run.Slug);
            }
        }

        return new(ScratchAdmission.Admitted, value, cleaned);
    }

    /// <summary>What the check says would send from a scratch scope, or null when every seam captures.</summary>
    private string? UncapturedSeams() => senders.Run() is { Ok: false } report ? report.Describe() : null;

    /// <summary>
    /// Counts the ledger and writes the new row in one hold of the admission lock, so two requests cannot
    /// both see room for one. The row is committed before this returns.
    /// </summary>
    private async Task<(ScratchAdmission, ScratchRun?)> AdmitAsync(string realTenant, Guid? startedBy, CancellationToken ct)
    {
        await using var gate = await TakeAdmissionLockAsync(ct);
        if (gate is null)
        {
            return (ScratchAdmission.DeploymentBusy, null);
        }

        if (gate.PoolerSuspected && AdvisoryLease.RefuseBehindPooler(configuration))
        {
            return (ScratchAdmission.Unsupported, null);
        }

        // A row the janitor has failed to clean for StuckAfterPasses passes holds no live work, and each run has a slug of its
        // own, so it stops counting here. The janitor still tries it every pass, and the gauge still counts it.
        var stuckAfter = options.StuckAfterPasses;
        await using var session = store.LightweightSession();
        if (await session.Query<ScratchRun>().AnyAsync(r => r.RealTenant == realTenant && r.FailedPasses < stuckAfter, ct))
        {
            return (ScratchAdmission.TenantBusy, null);
        }

        if (await session.Query<ScratchRun>().CountAsync(r => r.FailedPasses < stuckAfter, ct) >= options.MaxRunning)
        {
            return (ScratchAdmission.DeploymentBusy, null);
        }

        // A hard ceiling on every row, stuck ones too. A stuck row holds what its failed clean up left, so rows that no longer
        // count above must not pile up. It is the batch, so one janitor pass always reaches every row.
        var rows = await session.Query<ScratchRun>().CountAsync(ct);
        if (rows >= options.JanitorBatch)
        {
            var stuck = await session.Query<ScratchRun>().CountAsync(r => r.FailedPasses >= stuckAfter, ct);
            logger.LogWarning(
                "A configuration test was refused: the scratch run ledger holds {Rows} rows, {Stuck} of them stuck, and its ceiling is {Ceiling}. The janitor has to clean them, or an operator has to look at them",
                rows, stuck, options.JanitorBatch);
            return (ScratchAdmission.LedgerFull, null);
        }

        if (BetweenCountAndWrite is { } hook)
        {
            await hook();
        }

        var now = clock.GetUtcNow();
        var run = new ScratchRun
        {
            Id = Guid.NewGuid(),
            Slug = ScratchTenants.NewSlug(),
            RealTenant = realTenant,
            StartedBy = startedBy,
            StartedAt = now,
            LeaseUntil = now + options.RunTimeout + ScratchOptions.LeaseGrace,
            State = ScratchRunState.Running,
        };
        session.Store(run);
        await session.SaveChangesAsync(ct);
        return (ScratchAdmission.Admitted, run);
    }

    private const string NoErasureReason =
        "This deployment runs Erasure:Mode=None, which has no erasure path, and a clean up deletes what a run wrote, its events included. See DECISIONS.md D9.";

    private static readonly string PoolerReason =
        $"A pooler in transaction mode sits between this host and the database, and {AdvisoryLease.RefuseBehindPoolerKey} is on, so the locks that admit a run do not hold.";

    private async Task<AdvisoryLease?> TakeAdmissionLockAsync(CancellationToken ct)
    {
        var giveUp = clock.GetTimestamp();
        while (true)
        {
            if (await AdvisoryLease.AcquireAsync(store, ScratchLocks.Admit, ct) is { } lease)
            {
                return lease;
            }

            WhileWaitingForLock?.Invoke();
            if (clock.GetElapsedTime(giveUp) > AdmitWait)
            {
                return null;
            }

            await Task.Delay(AdmitRetry, ct);
        }
    }

    /// <summary>
    /// Removes the rows, then the ledger row if none is left. Never throws: what it cannot finish is left
    /// to the janitor, with the ledger row in place. Releases the lease last.
    /// </summary>
    private async Task<bool> FinishAsync(ScratchRun run, AdvisoryLease? lease)
    {
        try
        {
            using var budget = new CancellationTokenSource(ScratchOptions.CleanupBudget);
            var result = await cleaner.CleanAsync(run.Slug, budget.Token);
            if (result.Kind == ScratchCleanKind.Cleaned)
            {
                await using var done = store.LightweightSession();
                done.Delete<ScratchRun>(run.Id);
                await done.SaveChangesAsync(CancellationToken.None);
                return true;
            }

            logger.LogWarning(
                "Scratch tenant {Slug} was not fully removed ({Kind}); these sources still hold rows or cannot be checked: {Sources}. The janitor will finish it",
                run.Slug, result.Kind, string.Join(", ", result.Remaining));
            await MarkCleaningAsync(run);
            return false;
        }
        catch (OperationCanceledException ex)
        {
            logger.LogWarning(ex, "Removing scratch tenant {Slug} ran out of its {Budget} budget; the janitor will finish it", run.Slug, ScratchOptions.CleanupBudget);
            await MarkCleaningAsync(run);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Removing scratch tenant {Slug} failed; the janitor will finish it", run.Slug);
            await MarkCleaningAsync(run);
            return false;
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }
        }
    }

    private async Task MarkCleaningAsync(ScratchRun run)
    {
        try
        {
            await using var session = store.LightweightSession();
            run.State = ScratchRunState.Cleaning;
            session.Store(run);
            await session.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Marking scratch tenant {Slug} for the janitor failed; it is cleaned once its lease has passed", run.Slug);
        }
    }
}
