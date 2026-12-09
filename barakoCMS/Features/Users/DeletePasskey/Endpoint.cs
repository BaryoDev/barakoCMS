using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Users.DeletePasskey;

internal class Request
{
    /// <summary>Bound from the {userId} route segment.</summary>
    public Guid UserId { get; set; }

    /// <summary>Bound from the {passkeyId} route segment.</summary>
    public Guid PasskeyId { get; set; }

    public string Reason { get; set; } = string.Empty;
}

internal class Validator : FastEndpoints.Validator<Request>
{
    public Validator()
    {
        RuleFor(x => x.Reason).NotEmpty().MaximumLength(ResetMfa.Validator.MaxReasonLength);
    }
}

/// <summary>
/// DELETE /api/users/{userId}/passkeys/{passkeyId}: an administrator holding manage_users removes one
/// of another user's passkeys, in whichever tenant it was registered, for someone who lost a device.
/// It ends the user's sessions, as the MFA reset does. The checks are those of
/// <c>POST /api/users/{userId}/mfa/reset</c>. The removal is audited naming the administrator and the
/// owner is mailed. Your own passkeys are removed at /api/auth/passkeys/{id}.
/// </summary>
internal class Endpoint(
    IDocumentSession session,
    TenantContext tenant,
    IConfiguration configuration,
    IEmailService email,
    ILogger<Endpoint> logger) : Endpoint<Request>
{
    public override void Configure()
    {
        Delete("/api/users/{userId}/passkeys/{passkeyId}");
        Definition.RequireCapability(SystemCapabilities.ManageUsers, "SuperAdmin");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var verdict = await AdminPasskeyGuard.CheckAsync(session, tenant, configuration, User, req.UserId, refuseSelf: true, ct);
        if (!verdict.Allowed)
        {
            if (verdict.Status == 400)
            {
                ThrowError(verdict.Message!);
            }

            await verdict.SendAsync(HttpContext, ct);
            return;
        }

        var row = await session.LoadAsync<PasskeyCredential>(req.PasskeyId, ct);
        if (row is null || row.UserId != verdict.Target!.Id)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await AdminPasskeyRemoval.RemoveAsync(session, email, configuration, logger,
            Resolve<barakoCMS.Infrastructure.Services.ISessionEpochService>(),
            TenantSlugs.Normalise(tenant.Slug), verdict.ActorId, User.FindFirst("Username")?.Value, verdict.Target, [row],
            req.Reason, barakoCMS.Infrastructure.DeviceContext.From(HttpContext).IpAddress, ct);

        await Send.NoContentAsync(ct);
    }
}
