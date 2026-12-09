using FastEndpoints;
using FastEndpoints.Security;
using Marten;
using Marten.Patching;
using barakoCMS.Models;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;

namespace barakoCMS.Features.Auth.Otp;

internal class OtpVerifyRequest
{
    public string Email { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// The <c>approvalChallenge</c> the password sign-in returned with a device approval code. A
    /// tenant that does not allow sign-in codes spends an approval code only with it. Optional on a
    /// tenant that does, where a challenge that is sent must still match.
    /// </summary>
    public string? ApprovalChallenge { get; set; }
}

internal class OtpVerifyResponse
{
    public string Token { get; set; } = string.Empty;
    public DateTime Expiry { get; set; }
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime RefreshTokenExpiry { get; set; }

    /// <summary>
    /// True when the email code was correct but the account has MFA enabled: no tokens are issued. The
    /// client collects a TOTP/recovery code and calls /api/auth/mfa/verify with <see cref="MfaChallengeToken"/>.
    /// Mailbox possession is a first factor here, so it cannot stand in for the enrolled second factor.
    /// </summary>
    public bool RequiresMfa { get; set; }
    public string? MfaChallengeToken { get; set; }

    /// <summary>
    /// The second factors that can answer <see cref="MfaChallengeToken"/>: <c>totp</c> (a code from the authenticator
    /// app, or a recovery code, at /api/auth/mfa/verify) and, when the tenant allows passkeys and the user has one
    /// here, <c>passkey</c> (at /api/auth/mfa/passkey/start and /finish). Set with <see cref="RequiresMfa"/>.
    /// </summary>
    public string[]? MfaMethods { get; set; }
}

/// <summary>
/// POST /api/auth/otp/verify — exchange a valid email code for the same JWT + refresh token that
/// password login issues. Single-use, expiry-checked, with a per-code attempt cap.
/// </summary>
/// <remarks>
/// A code carries the purpose and tenant it was issued for. A sign-in code is spent only where the
/// tenant allows <c>otp</c>. A device approval code is spent only where the tenant allows the
/// password sign-in it completes, so a password-only tenant can approve a new device. Both are spent
/// only in the tenant that issued them, and an approval code only by the account it was issued to.
/// Where the tenant omits <c>otp</c>, an approval code is also spent only with the challenge the
/// login answer returned, checked before an attempt is counted. A tenant that refuses codes answers
/// 403 to every request that is not spending such an approval code, and to every failed attempt at
/// one, so the status does not say whether a code is pending. A request that sends the challenge looks
/// only at the approval code it matches, so a sign-in code requested for the same address, in this
/// tenant or another, does not stand in its way.
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class VerifyEndpoint(
    IDocumentSession session,
    IConfiguration config,
    barakoCMS.Core.Interfaces.IDeviceGate deviceGate,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant,
    barakoCMS.Infrastructure.Auth.ITokenIssuer tokenIssuer,
    barakoCMS.Infrastructure.Auth.Mfa.IMfaService mfa,
    barakoCMS.Infrastructure.Auth.Mfa.MfaFactors factors,
    barakoCMS.Infrastructure.Auth.IJwtMinter minter) : Endpoint<OtpVerifyRequest, OtpVerifyResponse>
{
    private const int MaxAttempts = 5;

    // Made the way the request endpoint hashes a code, so a miss costs what a real check costs.
    private static readonly string DummyCodeHash = BCrypt.Net.BCrypt.HashPassword("000000");

    public override void Configure()
    {
        Post("/api/auth/otp/verify");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting("auth"));
    }

    /// <summary>The same answer for an unknown address and a blocked one. A blocked one is audited.</summary>
    private async Task RefuseUnknownOrBlockedAsync(User? user, CancellationToken ct)
    {
        if (user is not null)
        {
            await barakoCMS.Infrastructure.Auth.AccountBlock.RecordRefusedLoginAsync(
                session, tenant.Slug, user, barakoCMS.Infrastructure.DeviceContext.From(HttpContext).IpAddress, ct);
        }

        await TrySaveAsync(ct);
        Fail("Invalid or expired code.");
    }

    /// <summary>
    /// Saves, reporting a lost optimistic-concurrency race rather than throwing.
    /// </summary>
    /// <remarks>
    /// <c>OtpCode</c> carries optimistic concurrency so two requests holding the same code cannot
    /// both consume it. That closes the race, but it means the loser's save throws, and an uncaught
    /// <c>ConcurrencyException</c> leaves this endpoint answering 500 to what is really just a code
    /// that has already been used. The loser is refused with the same message every other rejection
    /// here uses, so a caller cannot tell a lost race from a bad code.
    /// </remarks>
    private async Task<bool> TrySaveAsync(CancellationToken ct)
    {
        try
        {
            await session.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception e) when (ConcurrencyConflict.Is(e))
        {
            return false;
        }
    }

    // Whether the tenant allows sign-in by code. When it does not, every failure answers 403
    // with the refusal, whatever the cause.
    private bool _otpAllowed = true;

    private void Fail(string message)
    {
        if (!_otpAllowed)
        {
            ThrowError(barakoCMS.Infrastructure.Auth.TenantSignIn.RefusedMessage(TenantSignInPolicy.Otp), 403);
        }

        ThrowError(message);
    }

    /// <summary>
    /// The newest unspent, unexpired code for the address that may be spent here: issued in this
    /// tenant (a code stored without one was issued before tenants were recorded and goes anywhere),
    /// for a purpose this tenant allows, and, when a challenge is sent, an approval code that it matches. A code
    /// that fails any of these is not touched, so a request that cannot spend a code cannot use up
    /// its attempts. Both policy questions are asked whether or not a code exists, so an address with
    /// a pending code and one without cost the same queries.
    /// </summary>
    private async Task<OtpCode?> SpendableCodeAsync(string email, string? challenge, CancellationToken ct)
    {
        _otpAllowed = await barakoCMS.Infrastructure.Auth.TenantSignIn.AllowsAsync(session, tenant.Slug, TenantSignInPolicy.Otp, ct);
        var passwordAllowed = await barakoCMS.Infrastructure.Auth.TenantSignIn.AllowsAsync(session, tenant.Slug, TenantSignInPolicy.Password, ct);

        var pending = await session.Query<OtpCode>().Where(o => o.Email == email && !o.Consumed).ToListAsync(ct);
        return pending
            .Where(o => o.ExpiresAt >= DateTime.UtcNow && SpendableHere(o, passwordAllowed, challenge))
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefault();
    }

    private bool SpendableHere(OtpCode otp, bool passwordAllowed, string? challenge)
    {
        var sameTenant = otp.TenantSlug is null
            || barakoCMS.Infrastructure.Auth.TenantSlugs.Normalise(otp.TenantSlug) == barakoCMS.Infrastructure.Auth.TenantSlugs.Normalise(tenant.Slug);
        if (!sameTenant)
        {
            return false;
        }

        var purpose = otp.PurposeOrSignIn();

        // A challenge names an approval code and nothing else, so a sign-in code requested for the
        // same address cannot take the place of the code the challenge belongs to, or have its
        // attempts used by a request that is not for it.
        if (!string.IsNullOrEmpty(challenge))
        {
            return purpose == OtpPurposes.DeviceApproval && passwordAllowed
                && barakoCMS.Infrastructure.Auth.OtpChallenge.Matches(challenge, otp.ChallengeHash);
        }

        // With no challenge a code is spent only where the tenant allows codes, which is how both
        // purposes have always been spent there. The newest code is the target, and one at its
        // attempt cap stays the target instead of handing the caller an older code to guess at.
        return purpose switch
        {
            OtpPurposes.SignIn => _otpAllowed,
            OtpPurposes.DeviceApproval => passwordAllowed && _otpAllowed,
            _ => false,
        };
    }

    /// <summary>
    /// Counts a guess before it is checked. The increment is atomic in the database, so parallel
    /// requests each get their own number, and only a request whose number is within the cap gets
    /// its guess evaluated. Returns the code as it stands after the increment, or null when this
    /// request is over the cap.
    /// </summary>
    private async Task<OtpCode?> ReserveAttemptAsync(Guid id, CancellationToken ct)
    {
        session.Patch<OtpCode>(id).Increment(x => x.Attempts);
        await session.SaveChangesAsync(ct);

        var current = await session.LoadAsync<OtpCode>(id, ct);
        if (current is null || current.Consumed || current.Attempts > MaxAttempts)
            return null;

        return current;
    }

    private (string Token, DateTime Expiry) StoreRefreshToken(
        Guid userId, barakoCMS.Infrastructure.DeviceContext device, Guid sessionId, TimeSpan lifetime)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        var expiry = DateTime.UtcNow.Add(lifetime);
        session.Store(RefreshToken.StartSession(userId, token, expiry, device, "code", sessionId));
        return (token, expiry);
    }

    public override async Task HandleAsync(OtpVerifyRequest req, CancellationToken ct)
    {
        var email = (req.Email ?? string.Empty).Trim().ToLowerInvariant();
        var code = (req.Code ?? string.Empty).Trim();

        var otp = await SpendableCodeAsync(email, req.ApprovalChallenge?.Trim(), ct);

        if (otp == null)
        {
            BCrypt.Net.BCrypt.Verify(code, DummyCodeHash);
            Fail("Invalid or expired code.");
            return;
        }

        // A code over its cap pays for a hash like any other miss, so a spent code does not answer
        // faster than one still open.
        var reserved = otp.Attempts >= MaxAttempts ? null : await ReserveAttemptAsync(otp.Id, ct);
        if (reserved is null)
        {
            BCrypt.Net.BCrypt.Verify(code, DummyCodeHash);
            Fail("Too many attempts. Please request a new code.");
            return;
        }

        otp = reserved;

        if (!BCrypt.Net.BCrypt.Verify(code, otp.CodeHash))
        {
            Fail("Invalid or expired code.");
            return;
        }

        // Consume the code so it can't be reused.
        otp.Consumed = true;
        session.Update(otp);

        var user = await session.Query<User>()
            .Where(u => u.NormalizedEmail == email)
            .FirstOrDefaultAsync(ct);
        if (user == null || barakoCMS.Infrastructure.Auth.AccountBlock.Is(user))
        {
            await RefuseUnknownOrBlockedAsync(user, ct);
            return;
        }

        // An approval code was issued to one account, and stays that account's even if the address
        // has since moved to another. It is spent either way.
        if (otp.PurposeOrSignIn() == OtpPurposes.DeviceApproval && otp.UserId != user.Id)
        {
            await TrySaveAsync(ct);
            Fail("Invalid or expired code.");
            return;
        }

        await CompleteSignInAsync(user, ct);
    }

    private async Task CompleteSignInAsync(User user, CancellationToken ct)
    {
        // Before anything is trusted or challenged: an account the tenant would refuse a token has
        // its code spent and nothing else, so its device is never recorded as trusted.
        if (await tokenIssuer.TokenDenialAsync(user, tenant.Slug, ct) is not null)
        {
            await TrySaveAsync(ct);
            Fail("Invalid or expired code.");
            return;
        }

        // Mailbox possession is only a first factor. If the account has MFA enrolled, a valid email code
        // must NOT mint tokens on its own — otherwise an inbox compromise defeats the second factor.
        // Return the same challenge the password path does; the client completes /api/auth/mfa/verify.
        if (await mfa.IsEnabledAsync(user.Id, ct))
        {
            // Refuse on a lost race instead of issuing the challenge: the code was consumed by
            // the request that won, and one code must not yield two challenges.
            if (!await TrySaveAsync(ct)) { Fail("Invalid or expired code."); return; }
            var (challenge, _) = barakoCMS.Infrastructure.Auth.Mfa.MfaChallengeToken.Create(minter, config, user.Id, null, "code", tenant.Slug);
            await Send.ResponseAsync(new OtpVerifyResponse
            {
                RequiresMfa = true,
                MfaChallengeToken = challenge,
                MfaMethods = await factors.OfferedAsync(user.Id, "code", ct),
            });
            return;
        }

        // OTP proves possession of this device, so trust it. The gate (DeviceTrust module, if
        // installed) records/trusts the device and returns claims to bind the token to it.
        var device = barakoCMS.Infrastructure.DeviceContext.From(HttpContext);
        var deviceClaims = await deviceGate.TrustOnOtpAsync(user, device, ct);

        // Proving control of the mailbox says who you are, not which tenants you belong to — the
        // issuer still decides whether a token for this tenant may be minted.
        var sessionId = Guid.NewGuid();
        var issued = await tokenIssuer.IssueAccessTokenAsync(
            user, tenant.Slug, barakoCMS.Infrastructure.Auth.SessionRevocation.With(deviceClaims, sessionId), ct);
        if (!issued.Allowed)
        {
            await TrySaveAsync(ct); // keep the code consumed; refused either way
            Fail("Invalid or expired code.");
            return;
        }

        var (refreshTokenString, refreshTokenExpiry) = StoreRefreshToken(user.Id, device, sessionId, issued.RefreshLifetime);
        // The one that must not be best-effort. Losing here means another request consumed this
        // code, so returning the tokens computed above would mint a second session from one code,
        // which is the race the optimistic concurrency was added to stop.
        if (!await TrySaveAsync(ct)) { Fail("Invalid or expired code."); return; }

        // Also in a cookie page script cannot read. The body still carries it for
        // non-browser callers; see RefreshTokenCookie for why this is an addition.
        barakoCMS.Infrastructure.Auth.RefreshTokenCookie.Set(HttpContext, refreshTokenString, refreshTokenExpiry);

        await Send.ResponseAsync(new OtpVerifyResponse
        {
            Token = issued.Token,
            Expiry = issued.ExpiresAt,
            RefreshToken = refreshTokenString,
            RefreshTokenExpiry = refreshTokenExpiry,
        });
    }
}
