using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Mfa;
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
/// allow passkeys. The caller proves they are the owner first (see <see cref="PasskeyProof"/>): a step-up
/// token for an account with MFA, else the current password, else a sign-in from the last few minutes.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint(
    IDocumentSession session,
    TenantContext tenant,
    IConfiguration config,
    IMfaService mfa,
    PasskeyRelyingParty relyingParty) : Endpoint<PasskeyRegisterStartRequest, PasskeyRegisterStartResponse>
{
    /// <summary>Most passkeys one user holds in one tenant.</summary>
    internal const int MaxPerUser = 20;

    public override void Configure()
    {
        Post("/api/auth/passkeys/register/start");
        Claims("UserId");
        Options(x => x.RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.AuthPolicy));
    }

    public override async Task HandleAsync(PasskeyRegisterStartRequest req, CancellationToken ct)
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

        var proof = await PasskeyProof.CheckAsync(
            session, config, mfa, User, HttpContext.Request.Headers[StepUp.Header].ToString(), user, req.CurrentPassword, ct);
        if (!proof.Proven)
        {
            await RefuseAsync(slug, user, proof, ct);
            return;
        }

        // Every passkey this user holds at this relying party, in every tenant. The user handle is the
        // user id, so an authenticator that already holds one of them would replace it silently.
        var held = await session.Query<PasskeyCredential>()
            .Where(c => c.UserId == user.Id)
            .ToListAsync(ct);
        if (held.Count(c => c.TenantSlug == slug) >= MaxPerUser)
        {
            ThrowError($"A user can hold {MaxPerUser} passkeys. Delete one first.", 409);
            return;
        }

        var options = fido2.RequestNewCredential(CreationParams(user, held));

        var row = PasskeyChallenges.Stage(
            session, PasskeyChallenge.RegistrationPurpose, slug, user.Id, options.Challenge, options.ToJson());
        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(new PasskeyRegisterStartResponse
        {
            Options = PasskeyJson.Element(row.OptionsJson),
            ExpiresAt = row.ExpiresAt,
        }, cancellation: ct);
    }

    private async Task RefuseAsync(string slug, User user, PasskeyProofResult proof, CancellationToken ct)
    {
        await AuditLog.RecordAsync(session, slug, "auth.passkey.registration_refused", user.Id, user.Username,
            metadata: new() { ["reason"] = "proof_missing" },
            ipAddress: barakoCMS.Infrastructure.DeviceContext.From(HttpContext).IpAddress, ct: ct);
        await session.SaveChangesAsync(ct);
        if (proof.NeedsStepUp)
        {
            HttpContext.Response.Headers[StepUp.RequiredHeader] = "true";
        }

        ThrowError(proof.Message, 403);
    }

    private static RequestNewCredentialParams CreationParams(User user, IReadOnlyList<PasskeyCredential> held) => new()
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
        // ES256 is the WebAuthn baseline and RS256 is what Windows Hello's TPM keys use. EdDSA is left out on purpose.
        PubKeyCredParams = PasskeyJson.AllowedAlgorithms.Select(a => new PubKeyCredParam((Fido2NetLib.Objects.COSE.Algorithm)a)).ToList(),
    };
}
