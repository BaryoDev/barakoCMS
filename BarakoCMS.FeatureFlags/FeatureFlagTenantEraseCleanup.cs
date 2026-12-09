using barakoCMS.Modules;
using Marten;

namespace BarakoCMS.FeatureFlags;

/// <summary>
/// Takes an erased tenant's slug out of the tenant lists of the flags, so a tenant made later under the
/// same handle does not inherit a flag the old one had.
/// </summary>
/// <remarks>
/// An empty list means every tenant. A flag that listed only the erased slug would turn on for all of
/// them if the slug were just removed, so it is switched off instead: it applied to nobody else.
/// </remarks>
internal sealed class FeatureFlagTenantEraseCleanup(IDocumentSession session) : ITenantEraseCleanup
{
    public string Name => "feature flag tenant lists";

    public async Task<int> CleanUpAsync(string tenantSlug, int batchSize, CancellationToken cancellationToken)
    {
        // Flags are few and read in full, so the match is the one the evaluation uses (ignoring case).
        var flags = await session.Query<FeatureFlag>().ToListAsync(cancellationToken);
        var named = flags
            .Where(f => f.TenantSlugs.Any(s => string.Equals(s, tenantSlug, StringComparison.OrdinalIgnoreCase)))
            .Take(batchSize)
            .ToList();

        foreach (var flag in named)
        {
            flag.TenantSlugs.RemoveAll(s => string.Equals(s, tenantSlug, StringComparison.OrdinalIgnoreCase));
            if (flag.TenantSlugs.Count == 0)
            {
                flag.Enabled = false;
            }

            session.Store(flag);
        }

        await session.SaveChangesAsync(cancellationToken);
        return named.Count;
    }
}
