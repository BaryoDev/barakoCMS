using System.Security.Cryptography;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Mfa;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Fido2NetLib;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.Passkeys.SignInFinish;

/// <summary>
/// POST /api/auth/passkeys/sign-in/finish: verify the assertion and issue the tokens the code and link
/// routes issue. The challenge is spent by the first finish that names it, verified or not. The
/// passkey must belong to this tenant, its signature, origin, relying party id, user presence and
/// user verification must check out, and its counter must not go backwards.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint(
    IDocumentSession session,
    IConfiguration config,
    IDeviceGate deviceGate,
    TenantContext tenant,
    ITokenIssuer tokenIssuer,
    IMfaService mfa,
    IJwtMinter minter,
    PasskeyRelyingParty relyingParty) : Endpoint<PasskeySignInFinishRequest, PasskeySignInFinishResponse>
{
    public override void Configure()
    {
        Post("/api/auth/passkeys/sign-in/finish");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.AuthPolicy));
    }

    public override async Task OnBeforeHandleAsync(PasskeySignInFinishRequest req, CancellationToken ct)
    {
        if (!await TenantSignIn.AllowsAsync(session, tenant.Slug, TenantSignInPolicy.Passkey, ct))
        {
            ThrowError(TenantSignIn.RefusedMessage(TenantSignInPolicy.Passkey), 403);
        }
    }

    public override async Task HandleAsync(PasskeySignInFinishRequest req, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenant.Slug);
        if (relyingParty.For(HttpContext.Request) is not { } fido2)
        {
            ThrowError(PasskeyRefusals.NotConfigured, 503);
            return;
        }

        var assertion = PasskeyJson.Credential<AuthenticatorAssertionRawResponse>(req.Credential);
        var challenge = await PasskeyChallenges.TakeAsync(
            session, PasskeyChallenges.IdFromClientData(assertion?.Response?.ClientDataJson),
            PasskeyChallenge.SignInPurpose, slug, null, ct);
        var credential = assertion is null || challenge is null ? null : await FindAsync(assertion, slug, ct);
        if (assertion is null || challenge is null || credential is null)
        {
            ThrowError(PasskeyRefusals.Failed);
            return;
        }

        var user = await session.LoadAsync<User>(credential.UserId, ct);
        var device = DeviceContext.From(HttpContext);

        var result = await VerifyAsync(fido2, assertion, challenge, credential, ct);
        if (result is null || user is null)
        {
            await RefuseAsync(user, "passkey_invalid", device, ct);
            return;
        }

        // The signature is good, so the counter is the authenticator's. A counter that did not move
        // forward means the credential was copied, and the copy is refused.
        if (CounterDidNotAdvance(credential.SignCount, result.SignCount))
        {
            await RefuseAsync(user, "sign_count_regressed", device, ct);
            return;
        }

        if (AccountBlock.Is(user))
        {
            await AccountBlock.RecordRefusedLoginAsync(session, slug, user, device.IpAddress, ct);
            await TrySaveAsync(ct);
            ThrowError(PasskeyRefusals.Failed);
            return;
        }

        credential.SignCount = result.SignCount;
        credential.LastUsedAt = DateTime.UtcNow;
        session.Update(credential);

        await CompleteAsync(user, slug, device, ct);
    }

    private static bool CounterDidNotAdvance(long stored, uint reported) =>
        (stored > 0 || reported > 0) && reported <= stored;

    private async Task<PasskeyCredential?> FindAsync(AuthenticatorAssertionRawResponse assertion, string slug, CancellationToken ct)
    {
        var id = assertion.RawId is { Length: > 0 } ? PasskeyJson.Encode(assertion.RawId) : null;
        if (id is null)
        {
            return null;
        }

        var credential = await session.Query<PasskeyCredential>().FirstOrDefaultAsync(c => c.CredentialId == id, ct);
        return credential is not null && string.Equals(credential.TenantSlug, slug, StringComparison.Ordinal) ? credential : null;
    }

    /// <summary>The library's checks of the assertion. The counter is read from the result and judged by the caller.</summary>
    private async Task<Fido2NetLib.Objects.VerifyAssertionResult?> VerifyAsync(
        IFido2 fido2, AuthenticatorAssertionRawResponse assertion, PasskeyChallenge challenge,
        PasskeyCredential credential, CancellationToken ct)
    {
        var key = PasskeyJson.Decode(credential.PublicKey);
        var handle = PasskeyJson.UserHandle(credential.UserId);

        // The start call names nobody, so the authenticator has to say whose passkey this is.
        if (key is null || assertion.Response?.UserHandle is not { Length: > 0 } presented || !presented.AsSpan().SequenceEqual(handle))
        {
            return null;
        }

        try
        {
            return await fido2.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = assertion,
                OriginalOptions = AssertionOptions.FromJson(challenge.OptionsJson),
                StoredPublicKey = key,
                // The counter rule is applied by the caller, so a regression is audited as one.
                StoredSignatureCounter = 0,
                IsUserHandleOwnerOfCredentialIdCallback = (args, _) => Task.FromResult(
                    args.UserHandle.AsSpan().SequenceEqual(handle)
                    && PasskeyJson.Encode(args.CredentialId) == credential.CredentialId),
            }, ct);
        }
        catch (Exception ex) when (PasskeyJson.IsBadInput(ex))
        {
            return null;
        }
    }

    /// <summary>One answer for every refusal. A passkey that matched a user is audited.</summary>
    private async Task RefuseAsync(User? user, string reason, DeviceContext device, CancellationToken ct)
    {
        if (user is not null)
        {
            await AuditLog.RecordAsync(session, TenantSlugs.Normalise(tenant.Slug), "auth.login.failed", user.Id, user.Username,
                metadata: new() { ["reason"] = reason, ["method"] = TenantSignInPolicy.Passkey }, ipAddress: device.IpAddress, ct: ct);
        }

        await TrySaveAsync(ct);
        ThrowError(PasskeyRefusals.Failed);
    }

    private async Task CompleteAsync(User user, string slug, DeviceContext device, CancellationToken ct)
    {
        // Before the device is trusted or a challenge issued: an account the tenant would refuse a token is refused here.
        if (await tokenIssuer.TokenDenialAsync(user, slug, ct) is not null)
        {
            await RefuseAsync(user, "tenant_denied", device, ct);
            return;
        }

        // Without a second factor of its own the passkey is a first factor, like a mailbox is. With MFA
        // enrolled it cannot mint tokens alone.
        if (await mfa.IsEnabledAsync(user.Id, ct))
        {
            await AuditLog.RecordAsync(session, slug, "auth.mfa.challenge", user.Id, user.Username, ipAddress: device.IpAddress, ct: ct);
            if (!await TrySaveAsync(ct)) { ThrowError(PasskeyRefusals.Failed); return; }
            var (challenge, _) = MfaChallengeToken.Create(minter, config, user.Id, null, TenantSignInPolicy.Passkey);
            await Send.ResponseAsync(new PasskeySignInFinishResponse { RequiresMfa = true, MfaChallengeToken = challenge });
            return;
        }

        var deviceClaims = await deviceGate.TrustOnOtpAsync(user, device, ct);
        var sessionId = Guid.NewGuid();
        var issued = await tokenIssuer.IssueAccessTokenAsync(
            user, slug, SessionRevocation.With(deviceClaims, sessionId), ct);
        if (!issued.Allowed)
        {
            await RefuseAsync(user, "tenant_denied", device, ct);
            return;
        }

        var refresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        var refreshExpiry = DateTime.UtcNow.Add(issued.RefreshLifetime);
        session.Store(RefreshToken.StartSession(user.Id, refresh, refreshExpiry, device, TenantSignInPolicy.Passkey, sessionId));
        await AuditLog.RecordAsync(session, slug, "auth.login.succeeded", user.Id, user.Username,
            metadata: new() { ["method"] = TenantSignInPolicy.Passkey }, ipAddress: device.IpAddress, ct: ct);

        // Losing this save means another request moved the counter first, so no tokens may be returned.
        if (!await TrySaveAsync(ct)) { ThrowError(PasskeyRefusals.Failed); return; }

        RefreshTokenCookie.Set(HttpContext, refresh, refreshExpiry);

        await Send.ResponseAsync(new PasskeySignInFinishResponse
        {
            Token = issued.Token,
            Expiry = issued.ExpiresAt,
            RefreshToken = refresh,
            RefreshTokenExpiry = refreshExpiry,
            MfaEnrollmentRequired = issued.MfaEnrollmentRequired,
        });
    }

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
}
