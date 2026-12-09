using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Fido2NetLib;
using Fido2NetLib.Objects;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.Passkeys.RegisterStart;

/// <summary>
/// POST /api/auth/passkeys/register/start: begin registering a passkey for the signed-in user. Returns
/// the creation options and keeps their challenge for five minutes. Refused for a tenant that does not
/// allow passkeys.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint(
    IDocumentSession session,
    TenantContext tenant,
    PasskeyRelyingParty relyingParty) : EndpointWithoutRequest<PasskeyRegisterStartResponse>
{
    /// <summary>Most passkeys one user holds in one tenant.</summary>
    internal const int MaxPerUser = 20;

    public override void Configure()
    {
        Post("/api/auth/passkeys/register/start");
        Claims("UserId");
        Options(x => x.RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.AuthPolicy));
    }

    public override async Task HandleAsync(CancellationToken ct)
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

        var held = await session.Query<PasskeyCredential>()
            .Where(c => c.UserId == user.Id && c.TenantSlug == slug)
            .ToListAsync(ct);
        if (held.Count >= MaxPerUser)
        {
            ThrowError($"A user can hold {MaxPerUser} passkeys. Delete one first.", 409);
            return;
        }

        var options = fido2.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User
            {
                Id = PasskeyJson.UserHandle(user.Id),
                Name = string.IsNullOrWhiteSpace(user.Email) ? user.Username : user.Email,
                DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName,
            },
            ExcludeCredentials = held
                .Select(c => PasskeyJson.Decode(c.CredentialId))
                .OfType<byte[]>()
                .Select(id => new PublicKeyCredentialDescriptor(id))
                .ToList(),
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Required,
                UserVerification = UserVerificationRequirement.Required,
            },
            AttestationPreference = AttestationConveyancePreference.None,
        });

        var row = PasskeyChallenges.Stage(
            session, PasskeyChallenge.RegistrationPurpose, slug, user.Id, options.Challenge, options.ToJson());
        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(new PasskeyRegisterStartResponse
        {
            Options = PasskeyJson.Element(row.OptionsJson),
            ExpiresAt = row.ExpiresAt,
        }, cancellation: ct);
    }
}
