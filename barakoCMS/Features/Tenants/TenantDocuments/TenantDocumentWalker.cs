using Marten;

namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>How many rows of one source belong to the tenant.</summary>
internal sealed record TenantRowCount(string Name, Type? DocumentType, TenantKey Key, string KeyedBy, long Rows);

/// <summary>
/// One tenant's rows across every source, and the documents the walker cannot speak for.
/// </summary>
/// <param name="Tenant">The slug counted.</param>
/// <param name="Counts">One row per source.</param>
/// <param name="Unregistered">
/// Mapped documents nobody declared. A caller that deletes or moves data must refuse while this is not
/// empty, because a row of such a type would survive.
/// </param>
internal sealed record TenantDocumentCounts(
    string Tenant,
    IReadOnlyList<TenantRowCount> Counts,
    IReadOnlyList<Type> Unregistered)
{
    public long Total => Counts.Sum(c => c.Rows);
}

/// <summary>
/// The one list of where a tenant's data lives, shared by export, erase and archive. Internal, and
/// nothing routes to it.
/// </summary>
internal sealed class TenantDocumentWalker(IDocumentStore store, TenantDocumentCatalog catalog)
{
    /// <summary>Every source, and what is missing from it.</summary>
    public TenantDocumentInventory Inventory() => catalog.InventoryOf(store.Options);

    /// <summary>
    /// Counts the tenant's rows in every source. A tenant with no rows counts zero everywhere, and
    /// another tenant's rows are never in the number.
    /// </summary>
    public async Task<TenantDocumentCounts> CountAsync(string tenantSlug, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantSlug);

        var inventory = Inventory();
        var counts = new List<TenantRowCount>(inventory.Sources.Count);
        foreach (var source in inventory.Sources)
        {
            var rows = await source.CountAsync(store, tenantSlug, ct);
            counts.Add(new TenantRowCount(source.Name, source.DocumentType, source.Key, source.KeyedBy, rows));
        }

        return new TenantDocumentCounts(tenantSlug, counts, inventory.Unregistered);
    }
}
