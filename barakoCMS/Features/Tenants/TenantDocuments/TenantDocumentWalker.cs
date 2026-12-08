using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>How many rows of one source belong to the tenant.</summary>
internal sealed record TenantRowCount(string Name, Type? DocumentType, TenantKey Key, string KeyedBy, long Rows);

/// <summary>
/// One tenant's rows across every source, and what the walker cannot speak for.
/// </summary>
/// <param name="Tenant">The slug counted.</param>
/// <param name="Counts">One row per source.</param>
/// <param name="Unregistered">
/// Mapped documents nobody declared. A caller that deletes or moves data must refuse while this is not
/// empty, because a row of such a type would survive.
/// </param>
/// <param name="DisabledModules">
/// Installed modules that are switched off. Their tables are in no count, so a caller that deletes
/// data must refuse while this is not empty: the rows would come back when the module is switched on.
/// </param>
/// <param name="NotCounted">Stores that can hold the tenant's data and are not counted. A caller that deletes has to handle each.</param>
internal sealed record TenantDocumentCounts(
    string Tenant,
    IReadOnlyList<TenantRowCount> Counts,
    IReadOnlyList<Type> Unregistered,
    IReadOnlyList<string> DisabledModules,
    IReadOnlyList<TenantUncountedStore> NotCounted)
{
    public long Total => Counts.Sum(c => c.Rows);

    /// <summary>True when the counts cover every table the host has decided about, and no module is off.</summary>
    public bool CoversEverything => Unregistered.Count == 0 && DisabledModules.Count == 0;
}

/// <summary>
/// The one list of where a tenant's data lives, shared by export, erase and archive. Internal, and
/// nothing routes to it.
/// </summary>
internal sealed class TenantDocumentWalker(IDocumentStore store, TenantDocumentCatalog catalog, ModuleCatalogue modules)
{
    /// <summary>Every source, and what is missing from it.</summary>
    public TenantDocumentInventory Inventory() => catalog.InventoryOf(store.Options) with
    {
        DisabledModules = [.. modules.Entries.Where(m => !m.Enabled).Select(m => m.Name).Order(StringComparer.Ordinal)],
    };

    /// <summary>
    /// Counts the tenant's rows in every source. A tenant with no rows counts zero everywhere, and
    /// another tenant's rows are never in the number.
    /// </summary>
    /// <remarks>
    /// The tenant does not have to be registered: rows can sit in a partition whose registry row is
    /// gone or was never made, and those are the ones an erase must find. A slug that is not a handle
    /// is refused, because the rows are stored under the exact string and a miscased or padded slug
    /// would count zero and read as an empty tenant. The default tenant is accepted.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantSlug"/> is neither the default tenant nor a valid handle.</exception>
    public async Task<TenantDocumentCounts> CountAsync(string tenantSlug, CancellationToken ct = default)
    {
        if (tenantSlug != Models.Tenant.DefaultSlug && !TenantHandles.IsValidHandle(tenantSlug))
        {
            throw new ArgumentException(
                $"'{tenantSlug}' is not a tenant handle, so counting it would say zero for a tenant that may have rows. "
                + "A handle is 3 to 40 lower case letters, digits and hyphens.", nameof(tenantSlug));
        }

        var inventory = Inventory();
        var counts = new List<TenantRowCount>(inventory.Sources.Count);
        foreach (var source in inventory.Sources)
        {
            var rows = await source.CountAsync(store, tenantSlug, ct);
            counts.Add(new TenantRowCount(source.Name, source.DocumentType, source.Key, source.KeyedBy, rows));
        }

        return new TenantDocumentCounts(tenantSlug, counts, inventory.Unregistered, inventory.DisabledModules, inventory.NotCounted);
    }
}
