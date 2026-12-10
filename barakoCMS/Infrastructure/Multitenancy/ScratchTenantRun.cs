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
}

/// <param name="Admission">Whether the delegate ran.</param>
/// <param name="Value">What the delegate returned, when it ran.</param>
/// <param name="Cleaned">True when every row was removed and the ledger row is gone. False leaves it for the janitor.</param>
internal sealed record ScratchRunResult<T>(ScratchAdmission Admission, T? Value, bool Cleaned);

/// <summary>What a run's delegate is given: the scratch slug and a scope whose sessions all name it.</summary>
internal sealed record ScratchScope(string Slug, IServiceProvider Services);

/// <summary>
/// Runs a delegate in a scope for a new scratch tenant and removes everything the tenant wrote, however
/// the delegate ends.
/// </summary>
/// <remarks>
/// In order: admit the run (one for each real tenant, at most <see cref="ScratchOptions.MaxRunning"/> on the
/// deployment, counted from the ledger under a short lock), commit the ledger row, take the slug's
/// lease, and only then open a scope under the slug. The delegate gets the run timeout. In <c>finally</c>,
/// with no caller token and a bounded time, <see cref="ScratchCleaner"/> removes the rows, and the ledger
/// row goes only when a recount finds none. A clean up that fails or runs out of time leaves the row for
/// <see cref="ScratchTenantJanitor"/>, and so does a host that dies. This never writes under a real
/// tenant's slug: the scratch slug is made here, and the cleaner refuses any other.
/// </remarks>
internal sealed class ScratchTenantRun(
    IDocumentStore store,
    IServiceProvider services,
    ScratchCleaner cleaner,
    ScratchOptions options,
    TimeProvider clock,
    ILogger<ScratchTenantRun> logger)
{
    private static readonly TimeSpan AdmitWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AdmitRetry = TimeSpan.FromMilliseconds(25);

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

        var (admission, run) = await AdmitAsync(realTenant, startedBy, ct);
        if (run is null)
        {
            return new(admission, default, false);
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
            using var scope = services.CreateScopeForTenant(run.Slug);
            value = await body(new ScratchScope(run.Slug, scope.ServiceProvider), timeout.Token);
        }
        finally
        {
            cleaned = await FinishAsync(run, lease);
        }

        return new(ScratchAdmission.Admitted, value, cleaned);
    }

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

        await using var session = store.LightweightSession();
        if (await session.Query<ScratchRun>().AnyAsync(r => r.RealTenant == realTenant, ct))
        {
            return (ScratchAdmission.TenantBusy, null);
        }

        if (await session.Query<ScratchRun>().CountAsync(ct) >= options.MaxRunning)
        {
            return (ScratchAdmission.DeploymentBusy, null);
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

    private async Task<AdvisoryLease?> TakeAdmissionLockAsync(CancellationToken ct)
    {
        var giveUp = clock.GetTimestamp();
        while (true)
        {
            if (await AdvisoryLease.AcquireAsync(store, ScratchLocks.Admit, ct) is { } lease)
            {
                return lease;
            }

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

            logger.LogWarning("Scratch tenant {Slug} was not fully removed ({Kind}); the janitor will finish it", run.Slug, result.Kind);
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
