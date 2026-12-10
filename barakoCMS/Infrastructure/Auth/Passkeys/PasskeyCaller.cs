using System.Security.Claims;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>What every refusal in the passkey routes says.</summary>
internal static class PasskeyRefusals
{
    public const string NotConfigured =
        "Passkeys are not set up on this server. Set App:BaseUrl, or Passkeys:RpId and Passkeys:Origins.";

    /// <summary>The same words for an unknown, spent, expired or unverifiable ceremony, so nothing says which.</summary>
    public const string Failed = "The passkey could not be verified.";
}

/// <summary>The signed-in user behind a passkey management route.</summary>
internal static class PasskeyCaller
{
    /// <summary>
    /// The user the token names, or null when the token is not a user's, is for another tenant than
    /// the one the request is in, or the account is gone or blocked.
    /// </summary>
    public static async Task<User?> LoadAsync(IQuerySession session, ClaimsPrincipal principal, string tenantSlug, CancellationToken ct)
    {
        // An API key or a station acts for a machine. It has no password or second factor to prove
        // and no person to tell, so it manages no passkeys.
        if (principal.HasClaim("auth_method", "apikey") || principal.HasClaim("auth_method", "station")
            || !Guid.TryParse(principal.FindFirst("UserId")?.Value, out var userId)
            || !string.Equals(TenantSlugs.Normalise(principal.FindFirst("tenant")?.Value), tenantSlug, StringComparison.Ordinal))
        {
            return null;
        }

        var user = await session.LoadAsync<User>(userId, ct);
        return user is null || AccountBlock.Is(user) ? null : user;
    }
}
