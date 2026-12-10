using barakoCMS.Features.Accounts;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Tenants;

/// <summary>The tenant named by the route of an account-scoped tenant route, and the caller's reach over it.</summary>
/// <param name="Reach">The caller's reach, or null when they may manage no tenant at all (403).</param>
/// <param name="Tenant">The named tenant, or null when none exists or the caller's reach does not cover it (404).</param>
internal sealed record ManagedTenant(AccountReach? Reach, Tenant? Tenant);

/// <summary>
/// The one lookup behind <c>PUT /api/tenants/{handle}</c> and the routes that write another
/// tenant's settings by handle, so they refuse the same callers the same way.
/// </summary>
/// <remarks>
/// A tenant of an account the caller does not manage answers as a tenant that does not exist, so
/// the answer does not say which handles are taken. These routes carry the
/// <see cref="Infrastructure.Auth.AccountScopedManagement"/> metadata, which lets a manager of some
/// account past the capability gate, and this is where what they reach is checked.
/// </remarks>
internal static class ManagedTenants
{
    public static async Task<ManagedTenant> FindAsync(HttpContext http, IQuerySession session, string? handle, CancellationToken ct)
    {
        var reach = await AccountReach.ForAsync(http, session, ct);
        if (reach is null)
        {
            return new ManagedTenant(null, null);
        }

        var slug = handle?.ToLowerInvariant();
        var tenant = await session.Query<Tenant>().FirstOrDefaultAsync(x => x.Slug == slug, ct);
        // An erased tenant keeps only a tombstone row, and every route answers it as a tenant that does not exist.
        var found = tenant is not null && tenant.Status != TenantStatus.Erased && reach.Covers(tenant) ? tenant : null;
        return new ManagedTenant(reach, found);
    }
}
