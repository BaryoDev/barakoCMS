using System.Security.Claims;
using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Auth;

/// <summary>
/// The single place an access token is minted.
///
/// Every path that issues a token has to answer the same question first — <em>may this user hold a
/// token for this tenant at all?</em> — and it has to answer it identically. When each endpoint
/// asked on its own, three of the four forgot to ask: login, OTP verify and refresh all trusted the
/// resolved tenant (which comes from a client-supplied <c>X-Tenant</c> header) and minted a
/// <c>tenant</c> claim for it. Because role resolution falls back to the user's global roles when no
/// membership exists, any registered user could sign in against any tenant and receive a usable
/// token for it.
///
/// Routing all four through here means the check cannot be skipped by omission: there is no way to
/// get a token without going past <see cref="IssueAccessTokenAsync"/>.
/// </summary>
public interface ITokenIssuer
{
    /// <summary>
    /// Mints an access token scoped to <paramref name="tenantSlug"/>, or returns
    /// <see cref="TokenIssueResult.Denied"/> when the user has no claim to that tenant.
    ///
    /// Callers must treat a denied result as an authorization failure. Do not fall back to issuing a
    /// token for another tenant — that is the bug this type exists to prevent.
    /// </summary>
    /// <param name="user">The authenticated user. Authentication is the caller's job; this decides scope only.</param>
    /// <param name="tenantSlug">The tenant the token should be scoped to.</param>
    /// <param name="extraClaims">
    /// Additional claims to carry, e.g. DeviceTrust's device binding. Reserved claim names
    /// (<c>jti</c>, <c>UserId</c>, <c>Username</c>, <c>tenant</c>, role) are set here and cannot be
    /// overridden by this collection.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    Task<TokenIssueResult> IssueAccessTokenAsync(
        User user,
        string tenantSlug,
        IEnumerable<Claim>? extraClaims = null,
        CancellationToken ct = default);

    /// <summary>
    /// As <see cref="IssueAccessTokenAsync(User, string, IEnumerable{Claim}?, CancellationToken)"/>,
    /// but the token expires no later than <paramref name="notAfter"/>. A token exchanged for another
    /// one uses this, so the exchange cannot extend the session.
    /// </summary>
    /// <remarks>
    /// The default implementation cannot shorten a token it did not mint, so it refuses rather than
    /// return one that outlives the cap.
    /// </remarks>
    async Task<TokenIssueResult> IssueAccessTokenAsync(
        User user,
        string tenantSlug,
        IEnumerable<Claim>? extraClaims,
        DateTime? notAfter,
        CancellationToken ct = default)
    {
        var issued = await IssueAccessTokenAsync(user, tenantSlug, extraClaims, ct);
        return issued.Allowed && notAfter is { } cap && issued.ExpiresAt > cap
            ? TokenIssueResult.Denied("this issuer cannot cap a token's expiry")
            : issued;
    }

    /// <summary>
    /// Why <see cref="IssueAccessTokenAsync(User, string, IEnumerable{Claim}?, CancellationToken)"/>
    /// would refuse a token for the tenant, or null when it would grant one. Asked before a step
    /// that must not happen for a user who would be refused, such as trusting a device or mailing an
    /// approval code. Like <see cref="TokenIssueResult.DenialReason"/> it is for logs, not callers.
    /// </summary>
    /// <remarks>
    /// The default issues a token and discards it, so an issuer that persists or audits on issue
    /// should override it with a check that does neither.
    /// </remarks>
    async Task<string?> TokenDenialAsync(User user, string tenantSlug, CancellationToken ct = default)
    {
        var issued = await IssueAccessTokenAsync(user, tenantSlug, null, ct);
        return issued.Allowed ? null : issued.DenialReason ?? "token refused";
    }
}

/// <summary>Outcome of a token request. Check <see cref="Allowed"/> before using <see cref="Token"/>.</summary>
public sealed record TokenIssueResult
{
    private TokenIssueResult() { }

    /// <summary>False when the user may not hold a token for the requested tenant.</summary>
    public bool Allowed { get; private init; }

    /// <summary>The signed JWT. Empty when <see cref="Allowed"/> is false.</summary>
    public string Token { get; private init; } = string.Empty;

    /// <summary>The token's JWT ID, needed by callers that track revocation.</summary>
    public string Jti { get; private init; } = string.Empty;

    public DateTime ExpiresAt { get; private init; }

    /// <summary>Role names embedded in the token, for logging.</summary>
    public IReadOnlyList<string> Roles { get; private init; } = Array.Empty<string>();

    /// <summary>
    /// The user holds a role that requires MFA and has not turned it on. The token carries
    /// <c>mfa_enroll=required</c> and reaches only MFA setup, enable and status, refresh, and logout.
    /// </summary>
    public bool MfaEnrollmentRequired { get; private init; }

    /// <summary>The refresh lifetime when nothing shortens it.</summary>
    public static readonly TimeSpan DefaultRefreshLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a refresh token minted beside this access token may live: the deployment's seven
    /// days, or the tenant's session length when that is shorter.
    /// </summary>
    public TimeSpan RefreshLifetime { get; private init; } = DefaultRefreshLifetime;

    /// <summary>Why the request was denied. For logs — do not return this to the caller verbatim.</summary>
    public string? DenialReason { get; private init; }

    public static TokenIssueResult Granted(
        string token, string jti, DateTime expiresAt, IReadOnlyList<string> roles) =>
        new() { Allowed = true, Token = token, Jti = jti, ExpiresAt = expiresAt, Roles = roles };

    public static TokenIssueResult Granted(
        string token, string jti, DateTime expiresAt, IReadOnlyList<string> roles, bool mfaEnrollmentRequired) =>
        new()
        {
            Allowed = true, Token = token, Jti = jti, ExpiresAt = expiresAt, Roles = roles,
            MfaEnrollmentRequired = mfaEnrollmentRequired,
        };

    public static TokenIssueResult Granted(
        string token, string jti, DateTime expiresAt, IReadOnlyList<string> roles, bool mfaEnrollmentRequired,
        TimeSpan refreshLifetime) =>
        new()
        {
            Allowed = true, Token = token, Jti = jti, ExpiresAt = expiresAt, Roles = roles,
            MfaEnrollmentRequired = mfaEnrollmentRequired, RefreshLifetime = refreshLifetime,
        };

    public static TokenIssueResult Denied(string reason) =>
        new() { Allowed = false, DenialReason = reason };
}
