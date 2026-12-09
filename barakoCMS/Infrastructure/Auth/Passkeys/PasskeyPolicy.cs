using System.Runtime.CompilerServices;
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
    /// <summary>
    /// The relying party of each running host, by its document store, so <see cref="TenantSignIn.AllowsAsync"/>,
    /// which a module calls with a session alone, gives the same answer as the passkey routes.
    /// </summary>
    private static readonly ConditionalWeakTable<IDocumentStore, PasskeyRelyingParty> Parties = new();

    public static void Bind(IDocumentStore store, PasskeyRelyingParty relyingParty) => Parties.AddOrUpdate(store, relyingParty);

    public static bool Allows(string slug, Tenant? row, PasskeyRelyingParty? relyingParty) =>
        slug == Tenant.DefaultSlug
            ? relyingParty?.EnabledForDefaultTenant() == true
            : row is { Status: TenantStatus.Active } && row.SignIn.AllowsExplicitly(TenantSignInPolicy.Passkey);

    public static async Task<bool> AllowsAsync(IQuerySession session, PasskeyRelyingParty? relyingParty, string? tenantSlug, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenantSlug);
        var row = slug == Tenant.DefaultSlug ? null : await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct);
        return Allows(slug, row, relyingParty);
    }

    /// <summary>
    /// The same answer, for a caller with a session and no relying party. A store no host has bound
    /// answers no, and so do settings that leave passkeys unavailable, as the routes and the methods list do.
    /// </summary>
    public static async Task<bool> AllowsAsync(IQuerySession session, string? tenantSlug, CancellationToken ct)
    {
        var party = Parties.TryGetValue(session.DocumentStore, out var bound) ? bound : null;
        return party?.IsAvailable() == true && await AllowsAsync(session, party, tenantSlug, ct);
    }
}
