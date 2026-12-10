using System.Security.Cryptography;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Erasure;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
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
    /// <summary>Every row is gone but the tenant's own, kept as a tombstone, and the audit row is written.</summary>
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
    /// <summary>Ids of files whose bytes could not be removed. Their records are kept, and the next call tries them again.</summary>
    public IReadOnlyList<Guid> FailedFiles { get; init; } = [];

    /// <summary>Things that did not stop the erase and an operator should know.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>People whose only membership was this tenant, who keep their user row. Null before it was counted.</summary>
    public long? PeopleKept { get; init; }

    public static TenantEraseOutcome Refuse(string message, IReadOnlyList<string>? names = null) =>
        new(TenantEraseKind.Refused, message, names ?? [], new Dictionary<string, long>());
}

/// <summary>
/// Removes a tenant and everything that carries its id or slug, in batches, under a lock per tenant.
/// </summary>
/// <remarks>
/// What to remove is the list slice 1 built (<see cref="TenantDocumentWalker"/>), so a table added
/// later is erased, or refused, without anyone touching this class. Four things it cannot read from
/// that list are handled here by name: the bytes of stored files (through <see cref="IFileStore"/>),
/// the event streams that held the tenant's events, the projection floors table, and what a module
/// keeps on rows that are not the tenant's (<see cref="ITenantEraseCleanup"/>). Any other store the
/// list says it does not count makes the erase refuse.
///
/// The tenant's own row is the one row kept. It becomes a tombstone (status <see cref="TenantStatus.Erased"/>,
/// the slug and the counts of <see cref="TenantErasure"/>, nothing else), committed with the audit row.
/// It is kept so that every request to the slug is refused by the status check that already runs, and
/// so that a late write cannot make the slug look free. A call that stopped for any reason is finished
/// by calling again: every step removes what is there and treats an empty table as done.
/// </remarks>
internal sealed class TenantEraser(
    IDocumentStore store,
    TenantDocumentWalker walker,
    IServiceProvider services,
    ITenantDomainSource domains,
    PrivateSiteCache privateSite,
    PermissionExpiry permissions,
    ErasureOptions erasure,
    ILogger<TenantEraser> logger)
{
    /// <summary>The audit action, written once, in the platform's audit and not the erased tenant's.</summary>
    public const string AuditAction = "tenant.erased";

    internal const string FilesName = "files";
    internal const string EventStreamsName = "event streams";

    /// <summary>The documents the file store removes, bytes first, by source name (a document source is named by its type). The walker's sources for them only sweep what the store left.</summary>
    private static readonly HashSet<string> FileDocuments = ["BarakoCMS.Files.StoredFile", "BarakoCMS.Files.FileBlob"];

    /// <summary>Uncounted stores this class removes data from, so the list's refusal knows they are dealt with.</summary>
    private static readonly HashSet<string> HandledUncounted =
        [CoreTenantDocuments.ProjectionFloorsStore, CoreTenantDocuments.FileBytesStore];

    /// <summary>Tests only: runs after each batch, with the slug, so a test can fail an erase partway.</summary>
    internal Func<string, CancellationToken, Task>? AfterBatch { get; set; }

    /// <summary>The advisory lock key of a tenant's erase. An erase and a save of the tenant cannot hold it together.</summary>
    internal static long LockKey(string slug) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"barakocms:tenant-erase:{slug}")));

    /// <summary>The id of the audit row of one erase, from the slug and when it started, so a call that finishes twice writes one row.</summary>
    internal static Guid AuditId(string slug, DateTime startedAt) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"barakocms:tenant-erased:{slug}:{startedAt.Ticks}"))[..16]);

    /// <summary>What stops the tenant being erased now, as a refusal, or null.</summary>
    internal TenantEraseOutcome? RefusalFor(Tenant tenant)
    {
        if (erasure.Mode == ErasureMode.None)
        {
            return TenantEraseOutcome.Refuse(
                "This deployment runs Erasure:Mode=None, which has no erasure path, so a tenant is not erased either. See DECISIONS.md D9.");
        }

        // A tenant that an erase already started on may have been switched back on by a write that raced it. It is
        // switched off again when the erase goes on, so it is not refused here.
        if (tenant.Status == TenantStatus.Active && tenant.Erasure is null)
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
        if (FilesRefusal(tenant.Slug) is { } files)
        {
            unknown.Add(files);
        }

        return unknown.Count == 0
            ? null
            : TenantEraseOutcome.Refuse(
                "The tenant is not erased, because a place that can hold its rows is unknown here: " + string.Join("; ", unknown) + ".", unknown);
    }

    /// <summary>
    /// A tenant with an export queued or running is not erased, because the export would read rows that are going.
    /// The export refuses a tenant whose erase has started, so one of the two is first.
    /// </summary>
    private async Task<TenantEraseOutcome?> ActiveExportRefusalAsync(string slug, CancellationToken ct)
    {
        await using var session = store.QuerySession(TenantScopes.TenantIdFor(slug));
        return await session.Query<Exports.TenantExportJob>()
            .AnyAsync(j => j.State == Exports.TenantExportState.Queued || j.State == Exports.TenantExportState.Running, ct)
            ? TenantEraseOutcome.Refuse(
                "An export of this tenant is queued or running. Let it finish, or cancel it with DELETE /api/tenants/{handle}/exports/{id}, then erase.")
            : null;
    }

    /// <summary>A file store that cannot erase a tenant's files, named, so the refusal comes before anything is deleted.</summary>
    private string? FilesRefusal(string slug)
    {
        using var scope = services.CreateScopeForTenant(slug);
        return FileStoreOf(scope.ServiceProvider) is { CanEraseAll: false } store
            ? $"file store {store.GetType().Name} does not implement EraseAllAsync"
            : null;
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

        if (await ActiveExportRefusalAsync(slug, ct) is { } exporting)
        {
            return exporting;
        }

        await using var lease = await AdvisoryLease.AcquireAsync(store, LockKey(slug), ct);
        if (lease is null)
        {
            return TenantEraseOutcome.Refuse("Another erase of this tenant is running, or a save of it. Call again when it has finished.");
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

        // Read again under the lock too: an export that was started while this call waited for it.
        if (await ActiveExportRefusalAsync(slug, ct) is { } nowExporting)
        {
            return nowExporting;
        }

        try
        {
            return await EraseLockedAsync(slug, tenant, progress, lease, actorId, actorName, limits, ct);
        }
        catch (TenantEraseLeaseLostException lost)
        {
            logger.LogWarning("The erase of tenant {Tenant} lost its lock: {Reason}", slug, lost.Message);
            return TenantEraseOutcome.Refuse(lost.Message);
        }
    }

    private async Task<TenantEraseOutcome> EraseLockedAsync(
        string slug, Tenant tenant, IDocumentSession progress, AdvisoryLease lease,
        Guid actorId, string? actorName, TenantEraseLimits limits, CancellationToken ct)
    {
        // A tombstone is swept again with a fresh record. A tenant a racing write switched back on is
        // switched off before anything is removed, so nothing is served from a tenant that is half gone.
        if (tenant.Erasure is null || tenant.Erasure.CompletedAt is not null)
        {
            tenant.Erasure = new TenantErasure { StartedBy = actorId };
        }

        if (tenant.Status == TenantStatus.Active)
        {
            tenant.Status = TenantStatus.Suspended;
            domains.Invalidate();
        }

        // A scope for the tenant, so the file store reads and writes the tenant's partition.
        using var scope = services.CreateScopeForTenant(slug);
        var run = new Run(slug, tenant, progress, lease, limits, FileStoreOf(scope.ServiceProvider));
        tenant.Erasure.PeopleKept ??= await CountSoleMembersAsync(slug, ct);
        await run.SaveAsync(ct);
        await PurgeCdnAsync(run, ct);

        var remaining = await RunAsync(run, scope.ServiceProvider, ct);
        if (remaining.Count > 0)
        {
            return Partial(run, remaining);
        }

        return await FinishAsync(run, actorId, actorName, ct);
    }

    private static TenantEraseOutcome Partial(Run run, IReadOnlyList<string> remaining) =>
        new(TenantEraseKind.Partial, null, remaining, new Dictionary<string, long>(run.Tenant.Erasure!.Deleted))
        {
            FailedFiles = [.. run.FailedFiles],
            Warnings = [.. run.Warnings],
            PeopleKept = run.Tenant.Erasure.PeopleKept,
        };

    /// <summary>
    /// People who belonged to this tenant and to no other. Their user rows stay, because a person is not
    /// a tenant's data and may be signed up elsewhere later, so the response says how many there are.
    /// </summary>
    private async Task<long> CountSoleMembersAsync(string slug, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var members = await query.Query<Membership>().Where(m => m.TenantSlug == slug).Select(m => m.UserId).Distinct().ToListAsync(ct);
        var elsewhere = new HashSet<Guid>();
        foreach (var chunk in members.Chunk(1000))
        {
            var ids = chunk;
            elsewhere.UnionWith(await query.Query<Membership>()
                .Where(m => m.TenantSlug != slug && ids.Contains(m.UserId)).Select(m => m.UserId).Distinct().ToListAsync(ct));
        }

        return members.Count - elsewhere.Count;
    }

    /// <summary>
    /// Asks the CDN to drop everything of the tenant, once, before the settings that say how are removed.
    /// A failure is a warning and not a stop: a provider that is down would otherwise hold the erase for ever,
    /// and the copies then leave the CDN when their time to live ends.
    /// </summary>
    private async Task PurgeCdnAsync(Run run, CancellationToken ct)
    {
        var erasing = run.Tenant.Erasure!;
        if (erasing.CdnPurgedAt is not null || services.GetService<CdnPurgeSender>() is not { } sender)
        {
            return;
        }

        try
        {
            if (await sender.PurgeWholeTenantAsync(run.Slug, ct) is { Succeeded: false } failed)
            {
                run.Warnings.Add($"The CDN purge for this tenant failed (status {failed.Status?.ToString() ?? "none"}), so its cached copies stay until they expire.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The whole-tenant CDN purge for {Tenant} threw", run.Slug);
            run.Warnings.Add("The CDN purge for this tenant could not be sent, so its cached copies stay until they expire.");
        }

        // The deletes that follow are commits too, and a tenant with purging on answers each with a pending purge row.
        await sender.SwitchOffAsync(run.Slug, ct);
        erasing.CdnPurgedAt = DateTime.UtcNow;
        await run.SaveAsync(ct);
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

        /// <summary>Files whose bytes could not be removed in this call, skipped for the rest of it.</summary>
        public HashSet<Guid> FailedFiles { get; } = [];

        public List<string> Warnings { get; } = [];

        public Task SaveAsync(CancellationToken ct)
        {
            progress.Store(Tenant);
            return progress.SaveChangesAsync(ct);
        }

        public IDocumentSession Session => progress;
    }

    private delegate Task<int> Batch(int size, CancellationToken ct);

    /// <summary>Runs every step. Returns the tables that still hold rows, empty when nothing is left.</summary>
    private async Task<IReadOnlyList<string>> RunAsync(Run run, IServiceProvider scoped, CancellationToken ct)
    {
        var unfinished = new List<string>();
        var sources = walker.Inventory().Sources.Where(s => s.DocumentType != typeof(Tenant)).ToList();
        var fileSources = run.Files is null ? [] : sources.Where(s => FileDocuments.Contains(s.Name)).ToList();

        if (run.Files is { } files)
        {
            if (!await DrainAsync(run, FilesName, (size, token) => EraseFilesAsync(run, files, size, token), ct) || run.FailedFiles.Count > 0)
            {
                unfinished.Add(FilesName);
            }
        }

        // The records and bytes of files are the file store's to remove, bytes first. What the walker's sources for
        // them can still find is a row no file named, and they run only once every file went, so they cannot
        // remove a record whose bytes are still there.
        var steps = sources.Where(s => !fileSources.Contains(s))
            .Select<TenantRowSource, (string Name, Batch Run)>(s => (s.Name, (size, token) => s.EraseBatchAsync(store, run.Slug, size, token)))
            .ToList();
        steps.Add((EventStreamsName, (size, token) => EventStreamsErase.BatchAsync(store, run.Slug, size, token)));
        steps.Add((CoreTenantDocuments.ProjectionFloorsStore, (size, token) => ProjectionFloors.BatchAsync(store, run.Slug, size, token)));
        if (unfinished.Count == 0)
        {
            steps.AddRange(fileSources.Select<TenantRowSource, (string Name, Batch Run)>(
                s => (s.Name, (size, token) => s.EraseBatchAsync(store, run.Slug, size, token))));
        }

        foreach (var cleanup in scoped.GetServices<ITenantEraseCleanup>())
        {
            var each = cleanup;
            steps.Add((each.Name, (size, token) => each.CleanUpAsync(run.Slug, size, token)));
        }

        foreach (var (name, batch) in steps)
        {
            if (!await DrainAsync(run, name, batch, ct))
            {
                unfinished.Add(name);
            }
        }

        return unfinished.Count > 0 ? unfinished : await RowsLeftAsync(run.Slug, ct);
    }

    /// <summary>One batch of files: a file that fails stays, is reported, and is left out of the rest of the call.</summary>
    private static async Task<int> EraseFilesAsync(Run run, IFileStore files, int size, CancellationToken ct)
    {
        var result = await files.EraseAllAsync(size, run.FailedFiles, ct);
        run.FailedFiles.UnionWith(result.Failed);
        return result.Removed;
    }

    /// <summary>Removes batches until none is left or the call's budget is spent. False when it stopped with rows left.</summary>
    private async Task<bool> DrainAsync(Run run, string name, Batch batch, CancellationToken ct)
    {
        while (true)
        {
            if (run.Budget <= 0)
            {
                return false;
            }

            await EnsureLeaseAsync(run, ct);

            var failedBefore = run.FailedFiles.Count;
            var removed = await batch(Math.Min(run.BatchSize, run.Budget), ct);
            if (removed == 0 && run.FailedFiles.Count == failedBefore)
            {
                return true;
            }

            run.Budget -= removed;
            if (removed > 0)
            {
                run.Tenant.Erasure!.Deleted[name] = run.Tenant.Erasure.Deleted.GetValueOrDefault(name) + removed;
                await run.SaveAsync(ct);
            }

            if (AfterBatch is { } hook)
            {
                await hook(run.Slug, ct);
            }
        }
    }

    private static async Task EnsureLeaseAsync(Run run, CancellationToken ct)
    {
        if (!await run.Lease.IsHeldAsync(ct))
        {
            throw new TenantEraseLeaseLostException($"The erase of tenant {run.Slug} lost its lock, so it stopped before the next step. Call again.");
        }
    }

    /// <summary>Counts what the list still finds, which is how an erase proves it is done and not just out of batches.</summary>
    private async Task<IReadOnlyList<string>> RowsLeftAsync(string slug, CancellationToken ct) =>
        [.. (await walker.CountAsync(slug, ct)).Counts
            .Where(c => c.Rows > 0 && c.DocumentType != typeof(Tenant))
            .Select(c => c.Name)];

    /// <summary>
    /// Turns the tenant's row into a tombstone and writes the audit row in one commit, so a crash leaves
    /// either the tenant, still resumable, or both. The lock is checked right before the commit.
    /// </summary>
    /// <remarks>
    /// The recount that proves nothing is left runs just before, and runs once more after the commit.
    /// The two cannot share a transaction with the row: the list counts through one session per partition
    /// and a store, not through a session this one could hand it. A row found by the second count
    /// reopens the erase (<see cref="TenantErasure.CompletedAt"/> is cleared), and the next call sweeps it.
    /// Between the two nothing new can start, because the tenant is switched off, listed by no background
    /// pass, and refused by the status check.
    /// </remarks>
    private async Task<TenantEraseOutcome> FinishAsync(Run run, Guid actorId, string? actorName, CancellationToken ct)
    {
        var erasing = run.Tenant.Erasure!;
        await EnsureLeaseAsync(run, ct);

        erasing.CompletedAt = DateTime.UtcNow;
        Tombstone(run.Tenant, erasing.CompletedAt.Value);

        // Under the platform's slug, not the tenant's: the tenant's audit is gone with it, and the platform's is
        // where an operator looks. Counts only, so no entry data is kept here. The id comes from the slug and
        // the start, and a second finish of the same erase writes no second row (the log is append-only).
        await AuditLog.RecordOnceAsync(
            run.Session, AuditId(run.Slug, erasing.StartedAt), Tenant.DefaultSlug, AuditAction, actorId, actorName,
            targetType: "Tenant", targetId: run.Slug,
            metadata: new Dictionary<string, object>
            {
                ["counts"] = new Dictionary<string, long>(erasing.Deleted),
                ["total"] = erasing.Deleted.Values.Sum(),
                ["startedAt"] = erasing.StartedAt,
                ["startedBy"] = erasing.StartedBy.ToString(),
                ["peopleKept"] = erasing.PeopleKept ?? 0,
            },
            ct: ct);
        await run.SaveAsync(ct);

        domains.Invalidate();
        privateSite.Invalidate(run.Slug);
        permissions.ExpireAll();

        if (await RowsLeftAsync(run.Slug, ct) is { Count: > 0 } late)
        {
            erasing.CompletedAt = null;
            await run.SaveAsync(ct);
            return Partial(run, late);
        }

        logger.LogInformation("Erased tenant {Tenant}: {Rows} rows", run.Slug, erasing.Deleted.Values.Sum());
        return new(TenantEraseKind.Erased, null, [], new Dictionary<string, long>(erasing.Deleted))
        {
            Warnings = [.. run.Warnings],
            PeopleKept = erasing.PeopleKept,
        };
    }

    /// <summary>Leaves the slug, the status and the erase record, and clears everything else the row held.</summary>
#pragma warning disable CS0618 // The profile members are obsolete, and a tombstone holds none of them.
    internal static void Tombstone(Tenant tenant, DateTime at)
    {
        tenant.Status = TenantStatus.Erased;
        tenant.Name = string.Empty;
        tenant.LogoUrl = null;
        tenant.About = null;
        tenant.Location = null;
        tenant.LocationUrl = null;
        tenant.SocialHandle = null;
        tenant.Email = null;
        tenant.ContactUrl = null;
        tenant.Branding = new();
        tenant.Domains = new();
        tenant.SignUp = TenantSignUp.NotSet;
        tenant.SignUpRoleId = null;
        tenant.SignIn = new();
        tenant.AccountId = null;
        tenant.CreatedAt = at;
    }
#pragma warning restore CS0618
}

/// <summary>The lock an erase held was lost, so it stopped before writing more.</summary>
internal sealed class TenantEraseLeaseLostException(string message) : Exception(message);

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
