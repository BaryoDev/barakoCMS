using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Mfa;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Fido2NetLib;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.Mfa.PasskeyFinish;

/// <summary>
/// POST /api/auth/mfa/passkey/finish: answer an MFA challenge with a passkey, and get what a correct code at
/// <c>/api/auth/mfa/verify</c> gets. The challenge is spent by the first finish that names it, verified or not,
/// and only the MFA challenge token it was started with finishes it. The passkey must be the pending user's own,
/// in this tenant; its signature, origin, relying party id, user presence and verification must check out, and
/// its counter must not go backwards. A failed assertion counts toward the account's lock as a wrong code does,
/// and a locked account is refused before the challenge is spent. A passkey that signed in cannot also be the
/// second factor.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint(
    IDocumentSession session,
    IQuerySession query,
    IConfiguration config,
    TenantContext tenant,
    IMfaService mfa,
    AccountLockout lockout,
    MfaSignIn mfaSignIn,
    PasskeyRelyingParty relyingParty) : Endpoint<MfaPasskeyFinishRequest, VerifyResponse>
{
    public override void Configure()
    {
        Post("/api/auth/mfa/passkey/finish");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.AuthPolicy));
        Description(b => b
            .Produces<VerifyResponse>(200)
            .Produces(403)
            .Produces(503));
    }

    public override async Task OnBeforeHandleAsync(MfaPasskeyFinishRequest req, CancellationToken ct)
    {
        if (!await PasskeyPolicy.AllowsAsync(session, relyingParty, tenant.Slug, ct))
        {
            ThrowError(TenantSignIn.RefusedMessage(TenantSignInPolicy.Passkey), 403);
        }
    }

    public override async Task HandleAsync(MfaPasskeyFinishRequest req, CancellationToken ct)
    {
        if (relyingParty.For() is not { } fido2)
        {
            ThrowError(PasskeyRefusals.NotConfigured, 503);
            return;
        }

        var challenge = MfaChallengeToken.ValidatedChallenge(config, req.ChallengeToken, tenant.Slug);
        if (challenge is null)
        {
            ThrowError(MfaFactors.ExpiredMessage);
            return;
        }

        var device = DeviceContext.From(HttpContext);
        var user = await query.LoadAsync<User>(challenge.UserId, ct);
        if (user is null || AccountBlock.Is(user) || !await mfa.IsEnabledAsync(user.Id, ct))
        {
            await RefuseAsync(user, device, ct);
            return;
        }

        // The same lock as a wrong code meets, checked before the challenge is spent.
        if (AccountLockout.LockedMessage(user) is { } locked)
        {
            ThrowError(locked);
            return;
        }

        if (challenge.FirstFactor == TenantSignInPolicy.Passkey)
        {
            ThrowError(MfaFactors.SamePasskeyMessage);
            return;
        }

        var slug = TenantSlugs.Normalise(tenant.Slug);
        var assertion = PasskeyJson.Credential<AuthenticatorAssertionRawResponse>(req.Credential);
        var started = await PasskeyChallenges.TakeAsync(
            session, PasskeyChallenges.IdFromClientData(assertion?.Response?.ClientDataJson),
            PasskeyChallenge.MfaPurpose, slug, user.Id, ct, PasskeyChallenges.BindingFor(req.ChallengeToken));
        if (assertion is null || started is null)
        {
            // Nothing was guessed: there was no live challenge of this sign-in to answer.
            ThrowError(PasskeyRefusals.Failed);
            return;
        }

        var credential = await FindOwnAsync(assertion, user.Id, slug, ct);
        var result = credential is null ? null
            : await PasskeyAssertion.VerifyAsync(fido2, assertion, started.OptionsJson, credential, requireUserHandle: false, ct);
        if (credential is null || result is null)
        {
            await FailAsync(user, "passkey_invalid", device, ct);
            return;
        }

        if (PasskeyAssertion.CounterDidNotAdvance(credential.SignCount, result.SignCount))
        {
            await FailAsync(user, "sign_count_regressed", device, ct);
            return;
        }

        credential.SignCount = result.SignCount;
        credential.LastUsedAt = DateTime.UtcNow;
        session.Update(credential);

        await CompleteAsync(user, challenge, device, ct);
    }

    private async Task CompleteAsync(User user, MfaChallengeToken.Challenge challenge, DeviceContext device, CancellationToken ct)
    {
        MfaSignInResult? signedIn;
        try
        {
            // Saves the counter with the cleared failure count. Losing that save means another request moved the
            // counter first, so no tokens may be returned.
            signedIn = await mfaSignIn.CompleteAsync(
                user, challenge, device, MfaSignIn.Method(challenge.FirstFactor, MfaSignIn.PasskeyFactor),
                new() { ["method"] = MfaFactors.Passkey }, ct);
        }
        catch (Exception e) when (ConcurrencyConflict.Is(e))
        {
            signedIn = null;
        }

        if (signedIn is null)
        {
            ThrowError(PasskeyRefusals.Failed);
            return;
        }

        RefreshTokenCookie.Set(HttpContext, signedIn.RefreshToken, signedIn.RefreshTokenExpiry);

        await Send.ResponseAsync(VerifyResponse.Of(signedIn));
    }

    /// <summary>The credential the assertion names, when it is one of this user's in this tenant.</summary>
    private async Task<PasskeyCredential?> FindOwnAsync(
        AuthenticatorAssertionRawResponse assertion, Guid userId, string slug, CancellationToken ct)
    {
        if (assertion.RawId is not { Length: > 0 })
        {
            return null;
        }

        var id = PasskeyJson.Encode(assertion.RawId);
        var credential = await session.Query<PasskeyCredential>().FirstOrDefaultAsync(c => c.CredentialId == id, ct);
        return credential is not null && credential.UserId == userId
            && string.Equals(credential.TenantSlug, slug, StringComparison.Ordinal) ? credential : null;
    }

    /// <summary>A failed assertion for a live challenge counts toward the lock as a wrong code does.</summary>
    private async Task FailAsync(User user, string reason, DeviceContext device, CancellationToken ct)
    {
        await lockout.RecordWrongCodeAsync(
            session, query, tenant.Slug, user, "mfa", "auth.mfa.failed", device.IpAddress, ct, reason);
        ThrowError(PasskeyRefusals.Failed);
    }

    private async Task RefuseAsync(User? user, DeviceContext device, CancellationToken ct)
    {
        if (user is not null && AccountBlock.Is(user))
        {
            await AccountBlock.RecordRefusedLoginAsync(session, tenant.Slug, user, device.IpAddress, ct);
            await session.SaveChangesAsync(ct);
        }

        ThrowError(PasskeyRefusals.Failed);
    }
}
