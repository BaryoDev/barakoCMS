using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Fido2NetLib;
using Fido2NetLib.Objects;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.Passkeys.SignInStart;

/// <summary>
/// POST /api/auth/passkeys/sign-in/start: begin a passkey sign-in. Usernameless: it names no user and
/// lists no credential, so the browser offers the passkeys it holds for this site and the finish call
/// finds the person from the one chosen. The same answer for everyone, so it says nothing about who
/// has a passkey. Refused for a tenant that does not allow passkeys.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint(
    IDocumentSession session,
    TenantContext tenant,
    PasskeyRelyingParty relyingParty) : EndpointWithoutRequest<PasskeySignInStartResponse>
{
    public override void Configure()
    {
        Post("/api/auth/passkeys/sign-in/start");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.AuthPolicy));
        Description(b => b
            .Produces<PasskeySignInStartResponse>(200)
            .Produces(403)
            .Produces(503));
    }

    public override async Task HandleAsync(CancellationToken ct)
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

        var options = fido2.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = [],
            UserVerification = UserVerificationRequirement.Required,
        });

        var row = PasskeyChallenges.Stage(
            session, PasskeyChallenge.SignInPurpose, slug, null, options.Challenge, options.ToJson());
        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(new PasskeySignInStartResponse
        {
            Options = PasskeyJson.Element(row.OptionsJson),
            ExpiresAt = row.ExpiresAt,
        }, cancellation: ct);
    }
}
