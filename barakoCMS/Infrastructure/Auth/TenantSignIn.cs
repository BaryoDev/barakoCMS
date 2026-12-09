using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth;

/// <summary>Reads a tenant's allowed sign-in methods, for every path that starts a sign-in.</summary>
/// <remarks>
/// Public because the ExternalAuth module asks it, the same way it asks <see cref="SignUpPolicy"/>.
/// The default tenant and a slug nobody registered allow every built-in method but <c>passkey</c>.
/// </remarks>
public static class TenantSignIn
{
    /// <summary>
    /// Whether <paramref name="method"/> may start a sign-in in the tenant. For <c>passkey</c> this is the
    /// answer the passkey routes give: only an active tenant that names it, and the default tenant only
    /// when the deployment sets <c>Passkeys:Enabled</c>.
    /// </summary>
    public static Task<bool> AllowsAsync(IQuerySession session, string? tenantSlug, string method, CancellationToken ct) =>
        string.Equals(method?.Trim(), TenantSignInPolicy.Passkey, StringComparison.OrdinalIgnoreCase)
            ? Passkeys.PasskeyPolicy.AllowsAsync(session, tenantSlug, ct)
            : AllowsWhereAsync(session, tenantSlug, policy => policy.Allows(method), ct);

    /// <summary>
    /// Whether an emailed sign-in link may be requested or spent in the tenant, by
    /// <see cref="TenantSignInPolicy.AllowsMagicLink"/>. The default tenant and a slug nobody
    /// registered allow it, as they allow every built-in method.
    /// </summary>
    public static Task<bool> AllowsMagicLinkAsync(IQuerySession session, string? tenantSlug, CancellationToken ct) =>
        AllowsWhereAsync(session, tenantSlug, policy => policy.AllowsMagicLink(), ct);

    private static async Task<bool> AllowsWhereAsync(
        IQuerySession session, string? tenantSlug, Func<TenantSignInPolicy, bool> allows, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenantSlug);
        if (slug == Tenant.DefaultSlug)
        {
            return true;
        }

        var tenant = await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct);
        return tenant is null || allows(tenant.SignIn);
    }

    /// <summary>
    /// Whether the tenant names <paramref name="method"/>. For a method a module adds, which is off
    /// until named. The default tenant and a slug nobody registered name nothing, so this is false. So is a tenant that is not active.
    /// </summary>
    public static async Task<bool> AllowsExplicitlyAsync(IQuerySession session, string? tenantSlug, string method, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenantSlug);
        if (slug == Tenant.DefaultSlug)
        {
            return false;
        }

        var tenant = await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct);
        return tenant is not null && tenant.Status == TenantStatus.Active && tenant.SignIn.AllowsExplicitly(method);
    }

    public static string RefusedMessage(string method) => $"This tenant does not allow {method} sign-in.";
}
