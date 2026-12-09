using System.Security.Claims;
using System.Security.Cryptography;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Mfa;

/// <summary>What a finished second factor hands back: the tokens, before they are put in a response and a cookie.</summary>
internal sealed record MfaSignInResult(string Token, DateTime Expiry, string RefreshToken, DateTime RefreshTokenExpiry);

/// <summary>
/// Finishes a sign-in whose second factor has just passed, for every way of answering the MFA
/// challenge: a code at <c>/api/auth/mfa/verify</c> and a passkey at <c>/api/auth/mfa/passkey/finish</c>.
/// It clears the failure count, refuses an account the tenant would not give a token, trusts the
/// device, and in one database transaction grants what the challenge carries, issues the token and
/// stores the refresh token.
/// </summary>
internal sealed class MfaSignIn(
    IDocumentSession session,
    ITokenIssuer tokenIssuer,
    IDeviceGate deviceGate,
    IPermissionResolver permissions,
    IContentBatchRunner transaction,
    TenantContext tenant)
{
    /// <summary>Added to the method of a session whose second factor was a passkey.</summary>
    public const string PasskeyFactor = "passkey";

    /// <summary>
    /// The first factor the challenge carries, with the second added. A challenge without a first
    /// factor is a password. A code adds <c>+mfa</c> and a passkey adds <c>+mfa:passkey</c>.
    /// </summary>
    public static string Method(string? firstFactor, string? secondFactor = null)
    {
        var first = string.IsNullOrEmpty(firstFactor) ? "password" : firstFactor;
        return secondFactor is null ? $"{first}+mfa" : $"{first}+mfa:{secondFactor}";
    }

    private sealed record SignedIn(TokenIssueResult Issued, string Refresh, DateTime RefreshExpiry);

    /// <summary>
    /// Completes the sign-in, or returns null when the tenant refuses the account a token, or another
    /// request spent the challenge's grant first. Anything the caller staged on the session is saved
    /// with the cleared failure count. <c>auditMetadata</c> is added to the <c>auth.mfa.succeeded</c>
    /// record, to tell the factors apart.
    /// </summary>
    public async Task<MfaSignInResult?> CompleteAsync(
        User user, MfaChallengeToken.Challenge challenge, DeviceContext device, string method,
        Dictionary<string, object>? auditMetadata, CancellationToken ct)
    {
        // Success: clear the failed-attempts, then mint as password login does.
        AccountLockout.ClearFailures(session, user);
        await session.SaveChangesAsync(ct);

        // Completing MFA proves possession of this device; trust it and bind the token to it, so
        // MFA-issued tokens carry the same device claim (did) as the password and OTP paths.
        // A grant makes the user a member inside the sign-in transaction, so only a sign-in without
        // one can be refused before the device is trusted.
        if (challenge.Grant is null && await tokenIssuer.TokenDenialAsync(user, tenant.Slug, ct) is not null)
        {
            return null;
        }

        var deviceClaims = await deviceGate.TrustOnOtpAsync(user, device, ct);
        var signedIn = await SignInAsync(user, challenge.Grant, deviceClaims, device, method, auditMetadata, ct);
        return signedIn is null
            ? null
            : new MfaSignInResult(signedIn.Issued.Token, signedIn.Issued.ExpiresAt, signedIn.Refresh, signedIn.RefreshExpiry);
    }

    /// <summary>
    /// Grants what the challenge carries, issues the token and stores the refresh token in one
    /// database transaction, or null when the issuer refused. The issuer reads memberships, and it
    /// reads the grant through that transaction, so a refused sign-in grants nothing.
    /// </summary>
    private async Task<SignedIn?> SignInAsync(
        User user, PendingExternalGrant? grant, IReadOnlyList<Claim> deviceClaims, DeviceContext device,
        string method, Dictionary<string, object>? auditMetadata, CancellationToken ct)
    {
        var sessionId = Guid.NewGuid();
        var granted = false;
        SignedIn? signedIn;
        try
        {
            signedIn = await transaction.RunAsync<SignedIn?>(async (scope, token) =>
            {
                var writes = scope.GetRequiredService<IDocumentSession>();
                granted = await StageGrantAsync(writes, user, grant, token);
                await writes.SaveChangesAsync(token);

                var issued = await scope.GetRequiredService<ITokenIssuer>()
                    .IssueAccessTokenAsync(user, tenant.Slug, SessionRevocation.With(deviceClaims, sessionId), token);
                if (!issued.Allowed)
                {
                    return new ContentBatchOutcome<SignedIn?>(null, Commit: false);
                }

                var result = await StageSignInAsync(writes, user, issued, device, sessionId, method, auditMetadata, token);
                return new ContentBatchOutcome<SignedIn?>(result, Commit: true);
            }, ct);
        }
        catch (Exception ex) when (barakoCMS.Infrastructure.Filters.IdempotencyFilter.IsUniqueViolation(ex))
        {
            // Another verify of this challenge spent its grant first.
            return null;
        }

        if (signedIn is not null && granted)
        {
            permissions.InvalidateUserPermissions(user.Id);
        }

        return signedIn;
    }

    /// <summary>
    /// Stages the roles an external sign-in earned at first factor, now that the second has passed,
    /// and records the grant as spent, so the same challenge with another valid code grants nothing.
    /// The roles are checked again and the membership must still be Active, as at a sign-in with no
    /// second factor.
    /// </summary>
    /// <returns>True when a membership changed.</returns>
    private async Task<bool> StageGrantAsync(
        IDocumentSession writes, User user, PendingExternalGrant? grant, CancellationToken ct)
    {
        if (grant is null || !string.Equals(grant.TenantSlug, tenant.Slug, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var spent = SpentGrantJti(grant);
        if (await writes.Query<RevokedToken>().AnyAsync(r => r.TokenJti == spent, ct))
        {
            return false;
        }

        // Insert, not Store: a second verify racing this one fails on the unique jti at commit.
        writes.Insert(new RevokedToken
        {
            Id = Guid.NewGuid(),
            TokenJti = spent,
            UserId = user.Id,
            RevokedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.Add(MfaChallengeToken.Lifetime).AddMinutes(1),
            Reason = "mfa_grant_spent",
        });

        return await ExternalRoleGrant.StageAsync(writes, user, grant.TenantSlug, grant.RoleIds, grant.Source, ct);
    }

    /// <summary>
    /// The spent grant's key in the revoked token store, which already expires and purges what it
    /// holds. Prefixed so it can never equal an access token's jti, which is a bare guid.
    /// </summary>
    private static string SpentGrantJti(PendingExternalGrant grant) => $"mfa-grant:{grant.Id:N}";

    private async Task<SignedIn> StageSignInAsync(
        IDocumentSession writes, User user, TokenIssueResult issued, DeviceContext device, Guid sessionId,
        string method, Dictionary<string, object>? auditMetadata, CancellationToken ct)
    {
        var refresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        var refreshExpiry = DateTime.UtcNow.Add(issued.RefreshLifetime);
        writes.Store(RefreshToken.StartSession(user.Id, refresh, refreshExpiry, device, method, sessionId));
        await AuditLog.RecordAsync(writes, tenant.Slug, "auth.mfa.succeeded", user.Id, user.Username,
            metadata: auditMetadata, ipAddress: device.IpAddress, ct: ct);
        return new SignedIn(issued, refresh, refreshExpiry);
    }
}
