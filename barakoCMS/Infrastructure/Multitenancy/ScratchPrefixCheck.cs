using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// Refuses to start a host whose registry holds a tenant with a handle that starts with
/// <see cref="ScratchTenants.Prefix"/>.
/// </summary>
/// <remarks>
/// A handle with that start is refused on create and on import, so only a tenant made before the rule
/// can have one. Every background pass leaves such a slug out, as it does a scratch tenant, and the
/// edge refuses its requests, so the tenant would stop working with no message. Failing at start names
/// it. An erased tenant's tombstone holds no data and is not counted.
/// </remarks>
internal static class ScratchPrefixCheck
{
    private const int Listed = 20;

    public static async Task AssertAsync(IDocumentStore store, CancellationToken ct = default)
    {
        await using var query = store.QuerySession();
        var named = await query.Query<Tenant>()
            .Where(t => t.Status != TenantStatus.Erased && t.Slug.StartsWith(ScratchTenants.Prefix))
            .OrderBy(t => t.Slug)
            .Select(t => t.Slug)
            .Take(Listed)
            .ToListAsync(ct);

        if (named.Count > 0)
        {
            throw new InvalidOperationException(MessageFor(named));
        }
    }

    internal static string MessageFor(IReadOnlyList<string> slugs) =>
        $"The tenant registry holds {(slugs.Count == Listed ? $"at least {Listed} tenants" : $"{slugs.Count} tenant(s)")} whose handle starts with "
        + $"'{ScratchTenants.Prefix}': {string.Join(", ", slugs.Select(s => $"'{s}'"))}. "
        + $"6.0 keeps that start for scratch tenants, leaves a tenant with it out of every background pass and refuses its requests, so the host does not start. "
        + "Before you upgrade, move each such tenant to another handle (export it, import it under the new handle, see docs/tenant-export-import.md) and remove the old one. "
        + "See docs/upgrading-to-6.0.md.";
}
