using FastEndpoints;
using Marten;
using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Mfa;
using barakoCMS.Models;

namespace barakoCMS.Features.Auth.Mfa;

/// <summary>
/// POST /api/auth/mfa/verify — complete a two-step login. Takes the challenge token issued by
/// /api/auth/login (RequiresMfa) plus a TOTP or recovery code, and on success returns the same JWT +
/// refresh token password login issues. Wrong codes count toward the same lockout as password failures,
/// so the 6-digit space can't be brute-forced. A passkey answers the same challenge at
/// /api/auth/mfa/passkey/start and /finish.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class VerifyEndpoint(
    IMfaService mfa,
    IDocumentSession session,
    IQuerySession query,
    IConfiguration config,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant,
    AccountLockout lockout,
    MfaSignIn mfaSignIn) : Endpoint<VerifyRequest, VerifyResponse>
{
    public override void Configure()
    {
        Post("/api/auth/mfa/verify");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting("auth"));
    }

    private async Task RefuseAsync(User? user, DeviceContext device, CancellationToken ct)
    {
        if (user is not null && barakoCMS.Infrastructure.Auth.AccountBlock.Is(user))
        {
            await barakoCMS.Infrastructure.Auth.AccountBlock.RecordRefusedLoginAsync(
                session, tenant.Slug, user, device.IpAddress, ct);
            await session.SaveChangesAsync(ct);
        }

        ThrowError("Invalid code.");
    }

    public override async Task HandleAsync(VerifyRequest req, CancellationToken ct)
    {
        var device = DeviceContext.From(HttpContext);

        var challenge = MfaChallengeToken.ValidatedChallenge(config, req.ChallengeToken, tenant.Slug);
        if (challenge is null)
        {
            ThrowError("Your sign-in session expired. Enter your password again.");
            return;
        }

        var user = await query.LoadAsync<User>(challenge.UserId, ct);
        if (user is null || barakoCMS.Infrastructure.Auth.AccountBlock.Is(user) || !await mfa.IsEnabledAsync(user.Id, ct))
        {
            // The challenge was minted for this user, so this is an odd state; stay generic.
            await RefuseAsync(user, device, ct);
            return;
        }

        // Same lockout gate as password login — a locked account can't be MFA-brute-forced either.
        if (AccountLockout.LockedMessage(user) is { } locked)
        {
            ThrowError(locked);
            return;
        }

        if (!await mfa.VerifyCodeAsync(user.Id, req.Code, ct))
        {
            await lockout.RecordWrongCodeAsync(session, query, tenant.Slug, user, "mfa", "auth.mfa.failed",
                device.IpAddress, ct);

            ThrowError("Invalid code.");
            return;
        }

        var signedIn = await mfaSignIn.CompleteAsync(
            user, challenge, device, MfaSignIn.Method(challenge.FirstFactor), null, ct);
        if (signedIn is null)
        {
            ThrowError("Invalid code.");
            return;
        }

        // Also in a cookie page script cannot read. The body still carries it for
        // non-browser callers; see RefreshTokenCookie for why this is an addition.
        RefreshTokenCookie.Set(HttpContext, signedIn.RefreshToken, signedIn.RefreshTokenExpiry);

        await Send.ResponseAsync(VerifyResponse.Of(signedIn));
    }
}
