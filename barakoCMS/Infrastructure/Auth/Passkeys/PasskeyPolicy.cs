using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>
/// Whether passkeys are on for a tenant. Off until switched on, so a deployment that upgrades gains
/// no new way in: an empty <c>signIn.methods</c> list does not include <c>passkey</c> (see
/// <see cref="TenantSignInPolicy.Allows"/>). A tenant turns it on by naming it, and only while it is active.
/// The default tenant has no policy to name it in, so <c>Passkeys:Enabled</c> turns it on there. A slug nobody
/// registered has no passkeys.
/// </summary>
internal static class PasskeyPolicy
{
    public static bool Allows(string slug, Tenant? row, PasskeyRelyingParty relyingParty) =>
        slug == Tenant.DefaultSlug
            ? relyingParty.EnabledForDefaultTenant()
            : row is { Status: TenantStatus.Active } && row.SignIn.AllowsExplicitly(TenantSignInPolicy.Passkey);

    public static async Task<bool> AllowsAsync(IQuerySession session, PasskeyRelyingParty relyingParty, string? tenantSlug, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenantSlug);
        var row = slug == Tenant.DefaultSlug ? null : await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct);
        return Allows(slug, row, relyingParty);
    }
}
