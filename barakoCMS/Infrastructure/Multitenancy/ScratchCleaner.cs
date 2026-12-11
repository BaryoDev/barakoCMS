using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.OpenApi;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Multitenancy;

internal enum ScratchCleanKind
{
    /// <summary>Every source counts zero for the slug. The ledger row may go.</summary>
    Cleaned,

    /// <summary>The call stopped, rows or files were left, or a place no step reaches could hold some. The ledger row stays for the janitor.</summary>
    Incomplete,

    /// <summary>The slug does not pass <see cref="ScratchTenants.IsScratch"/>. Nothing was removed.</summary>
    NotScratch,

    /// <summary>No ledger row names the slug. Nothing was removed.</summary>
    NoLedgerRow,

    /// <summary>A registered tenant has this slug, so it is a customer's and never cleaned. Nothing was removed.</summary>
    RealTenant,
}

/// <param name="Kind">How the call ended.</param>
/// <param name="Remaining">The sources that still held rows after an incomplete call, or the places no step reaches.</param>
internal sealed record ScratchCleanResult(ScratchCleanKind Kind, IReadOnlyList<string> Remaining)
{
    /// <summary>True for the answers that say the slug is not one this may clean, whatever the ledger says.</summary>
    public bool Refused => Kind is ScratchCleanKind.NotScratch or ScratchCleanKind.NoLedgerRow or ScratchCleanKind.RealTenant;
}

/// <summary>
/// Removes every row a scratch tenant has, and the bytes of its files through the file store, with the steps the
/// tenant erase uses (<see cref="TenantRowCleaner"/>), and nothing else: no tombstone, no audit row, no deployment
/// wide cache expiry.
/// </summary>
/// <remarks>
/// The one place that decides a slug may be cleaned. It must pass <see cref="ScratchTenants.IsScratch"/>,
/// a ledger row must name it, and no registered tenant may hold it. Anything else is refused before a row
/// is touched, so a ledger row that was written wrongly can never turn this into a way to delete a
/// customer's data. The run and the janitor both clean through here.
///
/// It also runs every <see cref="barakoCMS.Modules.ITenantEraseCleanup"/> of the scope, with the scratch slug, which is not
/// a tenant handle.
/// </remarks>
internal sealed class ScratchCleaner(
    IDocumentStore store,
    TenantDocumentWalker walker,
    IServiceProvider services,
    IConfiguration configuration,
    PrivateSiteCache privateSite,
    DeliveryDocumentCache deliveryDocuments)
{
    /// <summary>Tests only: runs after each batch that removed rows, with the slug, so a test can stop a clean up partway.</summary>
    internal Func<string, CancellationToken, Task>? AfterBatch { get; set; }

    public async Task<ScratchCleanResult> CleanAsync(string slug, CancellationToken ct)
    {
        if (await RefusalAsync(slug, ct) is { } refused)
        {
            return refused;
        }

        using var scope = services.CreateScopeForTenant(slug);

        // A recount says zero for a place no step reaches, so with one known nothing is removed, as the tenant erase
        // refuses, and the clean up is never called complete: the ledger row stays.
        if (TenantRowCleaner.UnknownPlaces(walker.Inventory(), scope.ServiceProvider) is { Count: > 0 } unknown)
        {
            return new(ScratchCleanKind.Incomplete, unknown);
        }

        var sources = walker.Inventory().Sources.Where(s => s.DocumentType != typeof(Tenant)).ToList();
        var run = new CleanRun(TenantEraseLimits.From(configuration).BatchSize, slug, this);
        var left = await TenantRowCleaner.RunAsync(
            run, store, slug, sources, TenantRowCleaner.FileStoreOf(scope.ServiceProvider), run.FailedFiles, scope.ServiceProvider, ct);

        privateSite.Invalidate(slug);
        deliveryDocuments.Invalidate(slug);

        left.AddRange((await walker.CountAsync(slug, ct)).Counts
            .Where(c => c.Rows > 0 && c.DocumentType != typeof(Tenant))
            .Select(c => c.Name));
        return new(left.Count == 0 ? ScratchCleanKind.Cleaned : ScratchCleanKind.Incomplete, left);
    }

    /// <summary>
    /// The places that can hold a tenant's rows and that neither the recount nor the steps reach, as the tenant erase
    /// refuses on them: an undeclared document, a disabled module, a skipped library, an uncounted store, a file store
    /// that cannot erase a tenant's files. The projection floors and file bytes are not among them: the steps remove
    /// both, file bytes through the file store as the erase does. Empty means a recount of zero can be believed.
    /// </summary>
    /// <param name="slug">The tenant whose scope supplies the file store that is asked.</param>
    public IReadOnlyList<string> UnknownPlaces(string slug)
    {
        using var scope = services.CreateScopeForTenant(slug);
        return TenantRowCleaner.UnknownPlaces(walker.Inventory(), scope.ServiceProvider);
    }

    private async Task<ScratchCleanResult?> RefusalAsync(string slug, CancellationToken ct)
    {
        if (!ScratchTenants.IsScratch(slug))
        {
            return new(ScratchCleanKind.NotScratch, []);
        }

        await using var query = store.QuerySession();
        if (!await query.Query<ScratchRun>().AnyAsync(r => r.Slug == slug, ct))
        {
            return new(ScratchCleanKind.NoLedgerRow, []);
        }

        return await query.Query<Tenant>().AnyAsync(t => t.Slug == slug, ct)
            ? new(ScratchCleanKind.RealTenant, [])
            : null;
    }

    /// <summary>One call's state. There is no row budget and no lock to lose: the caller bounds it in time, and holds the slug's lease.</summary>
    private sealed class CleanRun(int batchSize, string slug, ScratchCleaner owner) : ITenantCleanRun
    {
        public int Budget { get; set; } = int.MaxValue;

        public int BatchSize => batchSize;

        /// <summary>Files whose bytes could not be removed in this call, skipped for the rest of it.</summary>
        public HashSet<Guid> FailedFiles { get; } = [];

        public int Unresolved => FailedFiles.Count;

        public Task BeforeBatchAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RemovedAsync(string name, int removed, CancellationToken ct) => Task.CompletedTask;

        public Task AfterBatchAsync(CancellationToken ct) => owner.AfterBatch is { } hook ? hook(slug, ct) : Task.CompletedTask;
    }
}
