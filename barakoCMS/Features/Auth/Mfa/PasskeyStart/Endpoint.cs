using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Mfa;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Fido2NetLib;
using Fido2NetLib.Objects;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.Mfa.PasskeyStart;

/// <summary>
/// POST /api/auth/mfa/passkey/start: begin answering an MFA challenge with a passkey. The options list the
/// pending user's own passkeys in this tenant and nobody else's, and the challenge they carry is kept for
/// five minutes, tied to the MFA challenge token it was started with. Refused for a tenant that does not
/// allow passkeys, for a user with no passkey here, for a locked account, and when the first factor was a
/// passkey already.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint(
    IDocumentSession session,
    IQuerySession query,
    IConfiguration config,
    TenantContext tenant,
    IMfaService mfa,
    MfaFactors factors,
    PasskeyRelyingParty relyingParty) : Endpoint<MfaPasskeyStartRequest, MfaPasskeyStartResponse>
{
    public override void Configure()
    {
        Post("/api/auth/mfa/passkey/start");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.AuthPolicy));
        Description(b => b
            .Produces<MfaPasskeyStartResponse>(200)
            .Produces(403)
            .Produces(503));
    }

    public override async Task OnBeforeHandleAsync(MfaPasskeyStartRequest req, CancellationToken ct)
    {
        if (!await PasskeyPolicy.AllowsAsync(session, relyingParty, tenant.Slug, ct))
        {
            ThrowError(TenantSignIn.RefusedMessage(TenantSignInPolicy.Passkey), 403);
        }
    }

    public override async Task HandleAsync(MfaPasskeyStartRequest req, CancellationToken ct)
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

        var user = await query.LoadAsync<User>(challenge.UserId, ct);
        if (user is null || AccountBlock.Is(user) || !await mfa.IsEnabledAsync(user.Id, ct))
        {
            if (user is not null && AccountBlock.Is(user))
            {
                await AccountBlock.RecordRefusedLoginAsync(session, tenant.Slug, user, DeviceContext.From(HttpContext).IpAddress, ct);
                await session.SaveChangesAsync(ct);
            }

            ThrowError(PasskeyRefusals.Failed);
            return;
        }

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

        var held = await factors.PasskeysAsync(user.Id, challenge.FirstFactor, ct);
        if (AssertionOptionsFor(fido2, held) is not { } options)
        {
            ThrowError(MfaFactors.NoPasskeyMessage);
            return;
        }

        var row = PasskeyChallenges.Stage(
            session, PasskeyChallenge.MfaPurpose, TenantSlugs.Normalise(tenant.Slug), user.Id, options.Challenge,
            options.ToJson(), PasskeyChallenges.BindingFor(req.ChallengeToken));
        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(new MfaPasskeyStartResponse
        {
            Options = PasskeyJson.Element(row.OptionsJson),
            ExpiresAt = row.ExpiresAt,
        }, cancellation: ct);
    }

    /// <summary>
    /// The request options for the user's own passkeys, or null when none of them decodes to a credential id:
    /// an empty list would make the options discoverable, so it counts as no passkey.
    /// </summary>
    private static AssertionOptions? AssertionOptionsFor(IFido2 fido2, IReadOnlyList<PasskeyCredential> held)
    {
        var allowed = held
            .Select(c => PasskeyJson.Decode(c.CredentialId))
            .OfType<byte[]>()
            .Select(id => new PublicKeyCredentialDescriptor(id))
            .ToList();
        return allowed.Count == 0
            ? null
            : fido2.GetAssertionOptions(new GetAssertionOptionsParams
            {
                AllowedCredentials = allowed,
                UserVerification = UserVerificationRequirement.Required,
            });
    }
}
