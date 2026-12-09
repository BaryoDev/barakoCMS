using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Fido2NetLib;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.Passkeys.RegisterFinish;

/// <summary>
/// POST /api/auth/passkeys/register/finish: verify what the authenticator made and store the passkey.
/// The challenge from the start call is spent by the first finish that names it, verified or not, and
/// only for the user and tenant it was started for.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint(
    IDocumentSession session,
    TenantContext tenant,
    PasskeyRelyingParty relyingParty) : Endpoint<PasskeyRegisterFinishRequest, PasskeyResponse>
{
    public override void Configure()
    {
        Post("/api/auth/passkeys/register/finish");
        Claims("UserId");
        Options(x => x.RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.AuthPolicy));
    }

    public override async Task HandleAsync(PasskeyRegisterFinishRequest req, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenant.Slug);
        if (!await TenantSignIn.AllowsAsync(session, slug, TenantSignInPolicy.Passkey, ct))
        {
            ThrowError(TenantSignIn.RefusedMessage(TenantSignInPolicy.Passkey), 403);
        }

        if (relyingParty.For(HttpContext.Request) is not { } fido2)
        {
            ThrowError(PasskeyRefusals.NotConfigured, 503);
            return;
        }

        var user = await PasskeyCaller.LoadAsync(session, User, slug, ct);
        if (user is null)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var response = PasskeyJson.Credential<AuthenticatorAttestationRawResponse>(req.Credential);
        var challenge = await PasskeyChallenges.TakeAsync(
            session, PasskeyChallenges.IdFromClientData(response?.Response?.ClientDataJson),
            PasskeyChallenge.RegistrationPurpose, slug, user.Id, ct);
        if (response is null || challenge is null)
        {
            ThrowError(PasskeyRefusals.Failed);
            return;
        }

        var registered = await VerifyAsync(fido2, response, challenge, ct);
        if (registered is null)
        {
            ThrowError(PasskeyRefusals.Failed);
            return;
        }

        var row = new PasskeyCredential
        {
            CredentialId = PasskeyJson.Encode(registered.Id),
            PublicKey = PasskeyJson.Encode(registered.PublicKey),
            SignCount = registered.SignCount,
            UserId = user.Id,
            TenantSlug = slug,
            Name = req.Name.Trim(),
            Transports = (response.Response.Transports ?? []).Select(t => t.ToString().ToLowerInvariant()).ToList(),
        };
        session.Store(row);
        await AuditLog.RecordAsync(session, slug, "auth.passkey.registered", user.Id, user.Username,
            targetType: nameof(PasskeyCredential), targetId: row.Id.ToString(),
            ipAddress: barakoCMS.Infrastructure.DeviceContext.From(HttpContext).IpAddress, ct: ct);
        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(PasskeyViews.Of(row), 201, ct);
    }

    private async Task<Fido2NetLib.Objects.RegisteredPublicKeyCredential?> VerifyAsync(
        IFido2 fido2, AuthenticatorAttestationRawResponse response, PasskeyChallenge challenge, CancellationToken ct)
    {
        try
        {
            return await fido2.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = response,
                OriginalOptions = CredentialCreateOptions.FromJson(challenge.OptionsJson),
                IsCredentialIdUniqueToUserCallback = async (args, token) =>
                {
                    var id = PasskeyJson.Encode(args.CredentialId);
                    return !await session.Query<PasskeyCredential>().AnyAsync(c => c.CredentialId == id, token);
                },
            }, ct);
        }
        catch (Exception ex) when (PasskeyJson.IsBadInput(ex))
        {
            return null;
        }
    }
}
