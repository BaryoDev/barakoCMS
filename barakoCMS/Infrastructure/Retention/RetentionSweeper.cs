using Marten;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Infrastructure.Multitenancy;

namespace barakoCMS.Infrastructure.Retention;

/// <summary>What one pass of <see cref="RetentionSweeper"/> did.</summary>
/// <param name="LockHeld">True when this node ran the whole pass, false when another node held the lock or this one lost it partway.</param>
/// <param name="Removed">Rows deleted across all declarations and tenants.</param>
/// <param name="TenantsSwept">Partitions that held something to look at.</param>
/// <param name="TenantsSkipped">Partitions listed but empty, left unopened beyond one existence check.</param>
/// <param name="WindowsDropped">
/// Table partitions dropped whole. The rows in them are not in <paramref name="Removed"/>: counting
/// them takes a scan of the partition, and with the tenant filter enforced a read of it that names a
/// tenant, so a drop is reported as the partitions it removed.
/// </param>
internal readonly record struct RetentionSweepResult(
    bool LockHeld, int Removed, int TenantsSwept, int TenantsSkipped, int WindowsDropped = 0);

/// <summary>
/// The one place that holds a retention advisory lock, walks the tenant partitions, deletes what
/// the declarations say is past its window, and logs the total.
/// </summary>
/// <remarks>
/// Three services used to carry their own copy of this. What each now supplies is a list of
/// <see cref="RetentionDeclaration"/> and, if it needs one, a step to run in a partition before the
/// deletes. Deleting by predicate is what lets a later change swap a declaration for a partition
/// drop without touching the services (#622). A declaration that is also an
/// <see cref="IPartitionDropping"/> drops whole partitions first, in the same pass and under the same
/// lock, and the row delete follows for what a drop cannot reach.
/// </remarks>
internal static class RetentionSweeper
{
    /// <summary>
    /// Runs one pass if no other node holds <paramref name="lockKey"/>.
    /// </summary>
    /// <param name="partitionsSql">The <c>select distinct tenant_id</c> used when partitions come from the rows.</param>
    /// <param name="beforeDeletes">Optional work in a partition before its deletes, returning rows it changed.</param>
    public static async Task<RetentionSweepResult> TrySweepAllTenantsAsync(
        IDocumentStore store,
        IConfiguration config,
        long lockKey,
        string partitionsSql,
        IReadOnlyList<RetentionDeclaration> declarations,
        DateTimeOffset nowUtc,
        ILogger logger,
        string label,
        CancellationToken ct,
        Func<IDocumentSession, CancellationToken, Task<int>>? beforeDeletes = null)
    {
        await using var lease = await TryLeaseAsync(store, config, lockKey, logger, label, ct);
        if (lease is null)
        {
            return new RetentionSweepResult(false, 0, 0, 0);
        }

        BindLease(declarations, lease);

        var tenants = await TenantPartitions.ListAsync(store, config, partitionsSql, ct);
        var windowsDropped = await DropWholeWindowsAsync(store, declarations, tenants, nowUtc, logger, label, ct);

        var removed = 0;
        var swept = 0;
        var skipped = 0;
        var held = true;

        foreach (var tenantId in tenants)
        {
            if (!await lease.IsHeldAsync(ct))
            {
                logger.LogWarning("The {Label} retention sweep lost its advisory lock; stopping", label);
                held = false;
                break;
            }

            try
            {
                await using var session = store.LightweightSession(tenantId);

                if (!await AnyRowsAsync(session, declarations, ct))
                {
                    skipped++;
                    continue;
                }

                swept++;
                if (beforeDeletes is not null) removed += await beforeDeletes(session, ct);
                removed += await SweepSessionAsync(session, tenantId, declarations, nowUtc, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                // One partition failing is that partition's problem. The ones after it still run, and
                // this one is tried again on the next pass.
                logger.LogError(ex, "The {Label} retention sweep failed in tenant {Tenant}; going on to the next", label, tenantId);
            }
        }

        if (removed > 0)
        {
            logger.LogInformation("{Label} retention removed {Count} row(s)", label, removed);
        }

        return new RetentionSweepResult(held, removed, swept, skipped, windowsDropped);
    }

    /// <summary>
    /// Lets each partitioned declaration drop the partitions that are wholly past retention, before
    /// the row delete. A failure is logged and the row delete runs anyway: it is the same rule over
    /// the rows, only slower.
    /// </summary>
    private static async Task<int> DropWholeWindowsAsync(
        IDocumentStore store, IReadOnlyList<RetentionDeclaration> declarations, IReadOnlyList<string> tenants,
        DateTimeOffset nowUtc, ILogger logger, string label, CancellationToken ct)
    {
        var dropped = 0;
        foreach (var declaration in declarations.OfType<IPartitionDropping>())
        {
            try
            {
                var result = await declaration.DropEligibleAsync(store, tenants, nowUtc, ct);
                LogDrop(logger, label, result);
                dropped += result.Dropped.Count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "The {Label} retention sweep failed to drop partitions; the row delete goes on", label);
            }
        }

        return dropped;
    }

    private static void LogDrop(ILogger logger, string label, PartitionDropResult result)
    {
        if (result.Dropped.Count > 0)
        {
            logger.LogInformation(
                "{Label} retention dropped {Count} partition(s): {Names}. Their rows are not in the removed row count",
                label, result.Dropped.Count, string.Join(", ", result.Dropped));
        }

        if (result.LockTimedOut)
        {
            logger.LogWarning(
                "The {Label} retention sweep could not detach and drop a partition within {Lock}s for the lock or {Statement}s for the statement; "
                + "the partition stays and the next pass tries again",
                label, (int)PartitionDropper.LockTimeout.TotalSeconds, (int)PartitionDropper.DropStatementTimeout.TotalSeconds);
        }

        if (result.Unknown > 0)
        {
            logger.LogWarning(
                "The {Label} table has {Count} partition(s) that are not day partitions this sweep made, or a DEFAULT partition under another name. "
                + "They are never dropped, and their expired rows are deleted by row",
                label, result.Unknown);
        }

        if (result.Orphaned is { Count: > 0 } orphaned)
        {
            logger.LogWarning(
                "The {Label} retention sweep detached {Names} but could not drop it; nothing reads it, drop it by hand",
                label, string.Join(", ", orphaned));
        }

        if (result.Failure is not null)
        {
            logger.LogError(result.Failure, "The {Label} retention sweep failed while dropping partitions; the row delete goes on", label);
        }

        if (result.Interrupted > 0)
        {
            logger.LogWarning(
                "The {Label} retention sweep left {Count} detach(es) pending; the next pass finishes them", label, result.Interrupted);
        }

        if (result.Remaining > 0)
        {
            logger.LogInformation(
                "{Label} retention has {Count} more partition(s) to drop, past the limit of {Limit} a pass; the next pass drops them and the row delete covers their expired rows now",
                label, result.Remaining, PartitionDropper.MaxWindowsPerPass);
        }
    }

    /// <summary>
    /// Runs one pass over a document type stored once for the deployment, in the default partition, if
    /// no other node holds <paramref name="lockKey"/>. For rows with no tenant partition of their own,
    /// where a walk over the tenants would visit the same rows once per tenant.
    /// </summary>
    public static async Task<RetentionSweepResult> TrySweepGlobalAsync(
        IDocumentStore store,
        IConfiguration config,
        long lockKey,
        IReadOnlyList<RetentionDeclaration> declarations,
        DateTimeOffset nowUtc,
        ILogger logger,
        string label,
        CancellationToken ct)
    {
        await using var lease = await TryLeaseAsync(store, config, lockKey, logger, label, ct);
        if (lease is null)
        {
            return new RetentionSweepResult(false, 0, 0, 0);
        }

        BindLease(declarations, lease);

        await using var session = store.LightweightSession();
        if (!await AnyRowsAsync(session, declarations, ct))
        {
            return new RetentionSweepResult(true, 0, 0, 1);
        }

        var removed = await SweepSessionAsync(session, session.TenantId, declarations, nowUtc, ct);
        if (removed > 0)
        {
            logger.LogInformation("{Label} retention removed {Count} row(s)", label, removed);
        }

        return new RetentionSweepResult(true, removed, 1, 0);
    }

    /// <summary>The lease, or null when another node holds the lock or this one sits behind a pooler it refuses.</summary>
    private static async Task<AdvisoryLease?> TryLeaseAsync(
        IDocumentStore store, IConfiguration config, long lockKey, ILogger logger, string label, CancellationToken ct)
    {
        var lease = await AdvisoryLease.AcquireAsync(store, lockKey, ct);
        if (lease is null)
        {
            logger.LogDebug("Another instance is sweeping {Label}; skipping this tick.", label);
            return null;
        }

        if (lease.PoolerSuspected)
        {
            AdvisoryLease.ReportPooler(logger, lockKey);
            if (AdvisoryLease.RefuseBehindPooler(config))
            {
                await lease.DisposeAsync();
                return null;
            }
        }

        return lease;
    }

    private static void BindLease(IReadOnlyList<RetentionDeclaration> declarations, AdvisoryLease lease)
    {
        foreach (var declaration in declarations) declaration.BindLease(lease.IsHeldAsync);
    }

    /// <summary>Runs every declaration against one session's partition. No lock, no tenant walk.</summary>
    public static async Task<int> SweepSessionAsync(
        IDocumentSession session,
        string tenantId,
        IReadOnlyList<RetentionDeclaration> declarations,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        var removed = 0;
        foreach (var declaration in declarations)
        {
            removed += await declaration.SweepAsync(session, tenantId, nowUtc, ct);
        }

        return removed;
    }

    private static async Task<bool> AnyRowsAsync(
        IQuerySession session, IReadOnlyList<RetentionDeclaration> declarations, CancellationToken ct)
    {
        foreach (var declaration in declarations)
        {
            if (await declaration.HasRowsAsync(session, ct)) return true;
        }

        return false;
    }
}
