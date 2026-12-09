using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Mfa;

/// <summary>
/// Which second factors an MFA challenge can be answered with. A code (a TOTP or a recovery code) is
/// always one. A passkey is another when passkeys are on for the tenant and can be worked out for this
/// server, the user holds one in the tenant, and the first factor was not that same passkey: a
/// passkey used to sign in cannot also be the second factor, or the sign-in would rest on one key.
/// </summary>
internal sealed class MfaFactors(IQuerySession session, PasskeyRelyingParty relyingParty, TenantContext tenant)
{
    public const string ExpiredMessage = "Your sign-in session expired. Enter your password again.";
    public const string NoPasskeyMessage = "This account has no passkey to answer with here.";
    public const string SamePasskeyMessage =
        "A passkey that signed you in cannot also be the second factor. Enter the code from your authenticator app.";

    /// <summary>A TOTP from the authenticator app, or a recovery code, sent to <c>/api/auth/mfa/verify</c>.</summary>
    public const string Totp = "totp";

    /// <summary>A passkey, answered at <c>/api/auth/mfa/passkey/start</c> and <c>/finish</c>.</summary>
    public const string Passkey = "passkey";

    /// <summary>The factor ids that can answer the challenge, for the <c>mfaMethods</c> field of a sign-in answer.</summary>
    public async Task<string[]> OfferedAsync(Guid userId, string? firstFactor, CancellationToken ct) =>
        await PasskeysAsync(userId, firstFactor, ct) is { Count: > 0 } ? [Totp, Passkey] : [Totp];

    /// <summary>
    /// The user's passkeys in this tenant when one may answer the challenge, otherwise an empty list.
    /// </summary>
    public async Task<IReadOnlyList<PasskeyCredential>> PasskeysAsync(Guid userId, string? firstFactor, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenant.Slug);
        if (firstFactor == TenantSignInPolicy.Passkey
            || !relyingParty.IsAvailable()
            || !await PasskeyPolicy.AllowsAsync(session, relyingParty, slug, ct))
        {
            return [];
        }

        return await session.Query<PasskeyCredential>()
            .Where(c => c.UserId == userId && c.TenantSlug == slug)
            .ToListAsync(ct);
    }
}
