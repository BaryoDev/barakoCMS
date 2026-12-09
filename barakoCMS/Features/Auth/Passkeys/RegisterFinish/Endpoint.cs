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
/// only for the user and tenant it was started for. A stored passkey ends the user's other sessions, as
/// turning on MFA does, and keeps the one the request came from.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint(
    IDocumentSession session,
    TenantContext tenant,
    IConfiguration config,
    barakoCMS.Core.Interfaces.IEmailService email,
    ILogger<Endpoint> logger,
    Microsoft.Extensions.Caching.Memory.IMemoryCache cache,
    PasskeyRelyingParty relyingParty) : Endpoint<PasskeyRegisterFinishRequest, PasskeyResponse>
{
    public override void Configure()
    {
        Post("/api/auth/passkeys/register/finish");
        Claims("UserId");
        Options(x => x.RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.AuthPolicy));
        Description(b => b
            .Produces<PasskeyResponse>(201)
            .Produces(401)
            .Produces(403)
            .Produces(409)
            .Produces(503));
    }

    public override async Task HandleAsync(PasskeyRegisterFinishRequest req, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenant.Slug);
        if (!await PasskeyPolicy.AllowsAsync(session, relyingParty, slug, ct))
        {
            ThrowError(TenantSignIn.RefusedMessage(TenantSignInPolicy.Passkey), 403);
        }

        if (relyingParty.For() is not { } fido2)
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

        // The start call checked this too. Two starts can both pass it, so the finish checks again.
        if (await session.Query<PasskeyCredential>().CountAsync(c => c.UserId == user.Id && c.TenantSlug == slug, ct)
            >= RegisterStart.Endpoint.MaxPerUser)
        {
            ThrowError($"A user can hold {RegisterStart.Endpoint.MaxPerUser} passkeys. Delete one first.", 409);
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
        if (registered is null || !PasskeyJson.UsesAllowedAlgorithm(registered.PublicKey))
        {
            ThrowError(PasskeyRefusals.Failed);
            return;
        }

        var row = NewRow(user, slug, req.Name, registered, response);
        session.Store(row);
        await AuditLog.RecordAsync(session, slug, "auth.passkey.registered", user.Id, user.Username,
            targetType: nameof(PasskeyCredential), targetId: row.Id.ToString(),
            ipAddress: barakoCMS.Infrastructure.DeviceContext.From(HttpContext).IpAddress, ct: ct);
        if (!await TrySaveAsync(ct))
        {
            ThrowError(PasskeyRefusals.Failed);
            return;
        }

        // The owner hears about the new passkey even if ending the other sessions fails below.
        await PasskeyNotice.SendAsync(email, config, logger, user, added: true, row.Name, ct);

        // A session someone else holds must not outlive the passkey they may just have planted. Every
        // other session ends, in every tenant, and the access tokens they hold stop working with them.
        await SessionRoutes.EndAllAsync(
            session, cache, slug, user.Id, user.Username, user.Id, SessionRoutes.CurrentOf(User), ct);

        await Send.ResponseAsync(PasskeyViews.Of(row), 201, ct);
    }

    private static PasskeyCredential NewRow(
        User user, string slug, string name, Fido2NetLib.Objects.RegisteredPublicKeyCredential registered,
        AuthenticatorAttestationRawResponse response) => new()
    {
        CredentialId = PasskeyJson.Encode(registered.Id),
        PublicKey = PasskeyJson.Encode(registered.PublicKey),
        SignCount = registered.SignCount,
        UserId = user.Id,
        TenantSlug = slug,
        Name = name.Trim(),
        Transports = (response.Response.Transports ?? []).Select(t => t.ToString().ToLowerInvariant()).ToList(),
    };

    /// <summary>
    /// Saves, and says false when another account registered the same credential id between the
    /// library's check and this write. The unique index is what keeps the id unique.
    /// </summary>
    private async Task<bool> TrySaveAsync(CancellationToken ct)
    {
        try
        {
            await session.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (barakoCMS.Infrastructure.Filters.IdempotencyFilter.IsUniqueViolation(ex))
        {
            return false;
        }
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
