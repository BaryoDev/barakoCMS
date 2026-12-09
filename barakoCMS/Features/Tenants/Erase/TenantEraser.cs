using System.Security.Cryptography;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Tenants.Erase;

/// <summary>How much one erase call does before it stops and says to call again.</summary>
/// <param name="BatchSize">Rows removed in one transaction.</param>
/// <param name="MaxRowsPerCall">Rows removed in one call, so one request does not run for as long as the tenant is large.</param>
internal sealed record TenantEraseLimits(int BatchSize, int MaxRowsPerCall)
{
    public const string BatchSizeKey = "Tenants:Erase:BatchSize";
    public const string MaxRowsPerCallKey = "Tenants:Erase:MaxRowsPerCall";

    public static TenantEraseLimits From(IConfiguration configuration) => new(
        Math.Max(1, configuration.GetValue(BatchSizeKey, 500)),
        Math.Max(1, configuration.GetValue(MaxRowsPerCallKey, 50_000)));
}

internal enum TenantEraseKind
{
    /// <summary>Every row is gone, the tenant's row too, and the audit row is written.</summary>
    Erased,

    /// <summary>The call stopped at its limit, or found rows left. Call again.</summary>
    Partial,

    NotFound,

    /// <summary>The tenant cannot be erased as it stands, or another erase holds it. Nothing was removed by this call.</summary>
    Refused,
}

/// <param name="Kind">How the call ended.</param>
/// <param name="Message">Why the call was refused, for a refusal.</param>
/// <param name="Names">What the refusal names (unknown tables), or the tables still holding rows on a partial call.</param>
/// <param name="Deleted">Rows removed so far across every call, by table.</param>
internal sealed record TenantEraseOutcome(
    TenantEraseKind Kind, string? Message, IReadOnlyList<string> Names, IReadOnlyDictionary<string, long> Deleted)
{
    public static TenantEraseOutcome Refuse(string message, IReadOnlyList<string>? names = null) =>
        new(TenantEraseKind.Refused, message, names ?? [], new Dictionary<string, long>());
}

/// <summary>
/// Removes a tenant and everything that carries its id or slug, in batches, under a lock per tenant.
/// </summary>
/// <remarks>
/// What to remove is the list slice 1 built (<see cref="TenantDocumentWalker"/>), so a table added
/// later is erased, or refused, without anyone touching this class. Three things it cannot read from
/// that list are handled here by name: the bytes of stored files (through <see cref="IFileStore"/>),
/// the event streams that held the tenant's events, and the projection floors table. Any other store the
/// list says it does not count makes the erase refuse.
///
/// The tenant's own row is removed last, in the same commit as the audit row, and holds the record of
/// how far the erase got (<see cref="TenantErasure"/>). A call that stopped for any reason is finished by
/// calling again: every step removes what is there and treats an empty table as done.
/// </remarks>
internal sealed class TenantEraser(
    IDocumentStore store,
    TenantDocumentWalker walker,
    IServiceProvider services,
    ITenantDomainSource domains,
    PrivateSiteCache privateSite,
    PermissionExpiry permissions,
    ILogger<TenantEraser> logger)
{
    /// <summary>The audit action, written once, in the platform's audit and not the erased tenant's.</summary>
    public const string AuditAction = "tenant.erased";

    internal const string FilesName = "files";
    internal const string EventStreamsName = "event streams";

    /// <summary>Uncounted stores this class removes data from, so the list's refusal knows they are dealt with.</summary>
    private static readonly HashSet<string> HandledUncounted =
        [CoreTenantDocuments.ProjectionFloorsStore, CoreTenantDocuments.FileBytesStore];

    /// <summary>Tests only: runs after each batch, with the slug, so a test can fail an erase partway.</summary>
    internal Func<string, CancellationToken, Task>? AfterBatch { get; set; }

    /// <summary>The advisory lock key of a tenant's erase. Two erases of one tenant cannot hold it together.</summary>
    internal static long LockKey(string slug) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"barakocms:tenant-erase:{slug}")));

    /// <summary>What stops the tenant being erased now, as a refusal, or null.</summary>
    internal TenantEraseOutcome? RefusalFor(Tenant tenant)
    {
        if (tenant.Status == TenantStatus.Active)
        {
            return TenantEraseOutcome.Refuse(
                "An active tenant cannot be erased. Switch it off first with PUT /api/tenants/{handle} and status Suspended or Archived.");
        }

        var inventory = walker.Inventory();
        var unknown = new List<string>();
        unknown.AddRange(inventory.Unregistered.Select(t => $"undeclared document {t.FullName}"));
        unknown.AddRange(inventory.DisabledModules.Select(m => $"disabled module {m}"));
        unknown.AddRange(inventory.SkippedLibraries.Select(l => $"skipped library {l}"));
        unknown.AddRange(inventory.NotCounted.Where(n => !HandledUncounted.Contains(n.Name)).Select(n => $"uncounted store {n.Name}"));

        return unknown.Count == 0
            ? null
            : TenantEraseOutcome.Refuse(
                "The tenant is not erased, because a place that can hold its rows is unknown here: " + string.Join("; ", unknown) + ".", unknown);
    }

    /// <summary>Erases the tenant, or as much of it as one call is allowed to.</summary>
    /// <exception cref="ArgumentException"><paramref name="slug"/> is the default tenant or not a handle.</exception>
    public async Task<TenantEraseOutcome> EraseAsync(
        string slug, Guid actorId, string? actorName, TenantEraseLimits limits, CancellationToken ct)
    {
        if (slug == Tenant.DefaultSlug || !TenantHandles.IsValidHandle(slug))
        {
            throw new ArgumentException($"'{slug}' is the default tenant or not a tenant handle.", nameof(slug));
        }

        await using var progress = store.LightweightSession();
        if (await progress.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct) is not { } found)
        {
            return new(TenantEraseKind.NotFound, null, [], new Dictionary<string, long>());
        }

        if (RefusalFor(found) is { } refused)
        {
            return refused;
        }

        await using var lease = await AdvisoryLease.AcquireAsync(store, LockKey(slug), ct);
        if (lease is null)
        {
            return TenantEraseOutcome.Refuse("Another erase of this tenant is running. Call again when it has finished.");
        }

        if (lease.PoolerSuspected)
        {
            return TenantEraseOutcome.Refuse(AdvisoryLease.PoolerMessage(LockKey(slug)));
        }

        // Read again under the lock: a call that held it before this one may have finished the erase.
        if (await progress.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct) is not { } tenant)
        {
            return new(TenantEraseKind.NotFound, null, [], new Dictionary<string, long>());
        }

        if (RefusalFor(tenant) is { } nowRefused)
        {
            return nowRefused;
        }

        tenant.Erasure ??= new TenantErasure { StartedBy = actorId };

        // A scope for the tenant, so the file store reads and writes the tenant's partition.
        using var scope = services.CreateScopeForTenant(slug);
        var run = new Run(slug, tenant, progress, lease, limits, FileStoreOf(scope.ServiceProvider));
        await run.SaveAsync(ct);

        var remaining = await RunAsync(run, ct);
        if (remaining.Count > 0)
        {
            return new(TenantEraseKind.Partial, null, remaining, new Dictionary<string, long>(tenant.Erasure.Deleted));
        }

        await FinishAsync(run, actorId, actorName, ct);
        return new(TenantEraseKind.Erased, null, [], new Dictionary<string, long>(run.Tenant.Erasure!.Deleted));
    }

    /// <summary>The file store of a host that stores files, or null: a host without one has registered a stand-in that refuses every member, and has no files to erase.</summary>
    private static IFileStore? FileStoreOf(IServiceProvider scoped) =>
        scoped.GetService<IFileStore>() is { } store and not NoFileStore ? store : null;

    /// <summary>One call's state: what is erased, where its progress is saved, and how much it may still do.</summary>
    private sealed class Run(
        string slug, Tenant tenant, IDocumentSession progress, AdvisoryLease lease, TenantEraseLimits limits, IFileStore? files)
    {
        public string Slug { get; } = slug;
        public IFileStore? Files { get; } = files;
        public Tenant Tenant { get; } = tenant;
        public AdvisoryLease Lease { get; } = lease;
        public int Budget { get; set; } = limits.MaxRowsPerCall;
        public int BatchSize => limits.BatchSize;

        public Task SaveAsync(CancellationToken ct)
        {
            progress.Store(Tenant);
            return progress.SaveChangesAsync(ct);
        }

        public IDocumentSession Session => progress;
    }

    /// <summary>Runs every step. Returns the tables that still hold rows, empty when nothing is left.</summary>
    private async Task<IReadOnlyList<string>> RunAsync(Run run, CancellationToken ct)
    {
        var steps = new List<(string Name, Func<int, CancellationToken, Task<int>> Batch)>();
        if (run.Files is { } files)
        {
            steps.Add((FilesName, (size, token) => files.EraseAllAsync(size, token)));
        }

        foreach (var source in walker.Inventory().Sources.Where(s => s.DocumentType != typeof(Tenant)))
        {
            steps.Add((source.Name, (size, token) => source.EraseBatchAsync(store, run.Slug, size, token)));
        }

        steps.Add((EventStreamsName, (size, token) => EventStreamsErase.BatchAsync(store, run.Slug, size, token)));
        steps.Add((CoreTenantDocuments.ProjectionFloorsStore, (size, token) => ProjectionFloors.BatchAsync(store, run.Slug, size, token)));

        var unfinished = new List<string>();
        foreach (var (name, batch) in steps)
        {
            if (!await DrainAsync(run, name, batch, ct))
            {
                unfinished.Add(name);
            }
        }

        return unfinished.Count > 0 ? unfinished : await RowsLeftAsync(run.Slug, ct);
    }

    /// <summary>Removes batches until none is left or the call's budget is spent. False when it stopped with rows left.</summary>
    private async Task<bool> DrainAsync(Run run, string name, Func<int, CancellationToken, Task<int>> batch, CancellationToken ct)
    {
        while (true)
        {
            if (run.Budget <= 0)
            {
                return false;
            }

            if (!await run.Lease.IsHeldAsync(ct))
            {
                throw new InvalidOperationException($"The erase of tenant {run.Slug} lost its lock, so it stopped. Call again.");
            }

            var removed = await batch(Math.Min(run.BatchSize, run.Budget), ct);
            if (removed == 0)
            {
                return true;
            }

            run.Budget -= removed;
            run.Tenant.Erasure!.Deleted[name] = run.Tenant.Erasure.Deleted.GetValueOrDefault(name) + removed;
            await run.SaveAsync(ct);
            if (AfterBatch is { } hook)
            {
                await hook(run.Slug, ct);
            }
        }
    }

    /// <summary>Counts what the list still finds, which is how an erase proves it is done and not just out of batches.</summary>
    private async Task<IReadOnlyList<string>> RowsLeftAsync(string slug, CancellationToken ct) =>
        [.. (await walker.CountAsync(slug, ct)).Counts
            .Where(c => c.Rows > 0 && c.DocumentType != typeof(Tenant))
            .Select(c => c.Name)];

    /// <summary>
    /// Removes the tenant's row and writes the audit row in one commit, so a crash leaves either the
    /// tenant, still resumable, or neither.
    /// </summary>
    private async Task FinishAsync(Run run, Guid actorId, string? actorName, CancellationToken ct)
    {
        var deleted = run.Tenant.Erasure!.Deleted;
        deleted[typeof(Tenant).FullName!] = 1;

        // Under the platform's slug, not the tenant's: the tenant's audit is gone with it, and the platform's is
        // where an operator looks. Counts only, so no entry data is kept here.
        await AuditLog.RecordAsync(
            run.Session, Tenant.DefaultSlug, AuditAction, actorId, actorName,
            targetType: "Tenant", targetId: run.Slug,
            metadata: new Dictionary<string, object>
            {
                ["counts"] = new Dictionary<string, long>(deleted),
                ["total"] = deleted.Values.Sum(),
                ["startedAt"] = run.Tenant.Erasure.StartedAt,
                ["startedBy"] = run.Tenant.Erasure.StartedBy.ToString(),
            },
            ct: ct);
        run.Session.Delete(run.Tenant);
        await run.Session.SaveChangesAsync(ct);

        domains.Invalidate();
        privateSite.Invalidate(run.Slug);
        permissions.ExpireAll();
        logger.LogInformation("Erased tenant {Tenant}: {Rows} rows", run.Slug, deleted.Values.Sum());
    }
}

/// <summary>The tenant's rows of the projection floors table, which a database that has not run migrations/5.6.1 does not have.</summary>
internal static class ProjectionFloors
{
    public static async Task<int> BatchAsync(IDocumentStore store, string tenantSlug, int batchSize, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        var table = $"{schema}.mt_event_projection_floors";
        var removed = 0;
        foreach (var partition in TenantRowSource.PartitionsOf(tenantSlug))
        {
            if (removed >= batchSize)
            {
                break;
            }

            await using var session = TenantRowSource.OpenWritePartition(store, partition);
            var exists = await session.QueryAsync<bool>("select to_regclass(?) is not null", ct, table);
            if (!exists.Single())
            {
                return removed;
            }

            removed += await TenantRowSource.DeleteLimitedAsync(session, table, "tenant_id", partition, batchSize - removed, ct);
        }

        return removed;
    }
}
