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

    /// <summary>The call stopped, rows were left, or a place the inventory cannot see could hold some. The ledger row stays for the janitor.</summary>
    Incomplete,

    /// <summary>The slug does not pass <see cref="ScratchTenants.IsScratch"/>. Nothing was removed.</summary>
    NotScratch,

    /// <summary>No ledger row names the slug. Nothing was removed.</summary>
    NoLedgerRow,

    /// <summary>A registered tenant has this slug, so it is a customer's and never cleaned. Nothing was removed.</summary>
    RealTenant,
}

/// <param name="Kind">How the call ended.</param>
/// <param name="Remaining">The sources that still held rows after an incomplete call.</param>
internal sealed record ScratchCleanResult(ScratchCleanKind Kind, IReadOnlyList<string> Remaining)
{
    /// <summary>True for the answers that say the slug is not one this may clean, whatever the ledger says.</summary>
    public bool Refused => Kind is ScratchCleanKind.NotScratch or ScratchCleanKind.NoLedgerRow or ScratchCleanKind.RealTenant;
}

/// <summary>
/// Removes every row a scratch tenant has, with the steps the tenant erase uses (<see cref="TenantRowCleaner"/>),
/// and nothing else: no tombstone, no audit row, no deployment wide cache expiry.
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

        var sources = walker.Inventory().Sources.Where(s => s.DocumentType != typeof(Tenant)).ToList();
        using var scope = services.CreateScopeForTenant(slug);
        var run = new CleanRun(TenantEraseLimits.From(configuration).BatchSize, slug, this);
        foreach (var step in TenantRowCleaner.StepsFor(store, slug, sources, [], scope.ServiceProvider))
        {
            await TenantRowCleaner.DrainAsync(run, step, ct);
        }

        privateSite.Invalidate(slug);
        deliveryDocuments.Invalidate(slug);

        var left = (await walker.CountAsync(slug, ct)).Counts
            .Where(c => c.Rows > 0 && c.DocumentType != typeof(Tenant))
            .Select(c => c.Name)
            .ToList();

        // A recount of the inventory says zero for a place the inventory does not hold, so with one known the clean up is
        // never called complete, and the ledger row stays.
        left.AddRange(UnknownPlaces());
        return new(left.Count == 0 ? ScratchCleanKind.Cleaned : ScratchCleanKind.Incomplete, left);
    }

    /// <summary>
    /// The places that can hold a tenant's rows and that neither the recount nor the steps reach, as the tenant erase
    /// would refuse on them: an undeclared document, a disabled module, a skipped library, an uncounted store. File
    /// bytes and projection floors are dealt with, as in the erase (a scratch run never writes file bytes, which the
    /// capture of the file store holds). Empty means a recount of zero can be believed.
    /// </summary>
    public IReadOnlyList<string> UnknownPlaces() => TenantRowCleaner.UnknownPlaces(walker.Inventory(), Handled);

    private static readonly HashSet<string> Handled = [CoreTenantDocuments.ProjectionFloorsStore, CoreTenantDocuments.FileBytesStore];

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

        public int Unresolved => 0;

        public Task BeforeBatchAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RemovedAsync(string name, int removed, CancellationToken ct) => Task.CompletedTask;

        public Task AfterBatchAsync(CancellationToken ct) => owner.AfterBatch is { } hook ? hook(slug, ct) : Task.CompletedTask;
    }
}
