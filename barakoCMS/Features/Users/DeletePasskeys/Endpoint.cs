using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Users.DeletePasskeys;

internal class Request
{
    /// <summary>Bound from the {userId} route segment.</summary>
    public Guid UserId { get; set; }

    public string Reason { get; set; } = string.Empty;
}

internal class Response
{
    public int Removed { get; set; }
}

internal class Validator : FastEndpoints.Validator<Request>
{
    public Validator()
    {
        RuleFor(x => x.Reason).NotEmpty().MaximumLength(ResetMfa.Validator.MaxReasonLength);
    }
}

/// <summary>
/// DELETE /api/users/{userId}/passkeys: an administrator holding manage_users removes every passkey
/// another user holds, in every tenant, for someone who lost a device. A user with none still gets 200
/// with <c>removed</c> 0, so the call can be repeated. The checks are those of
/// <c>POST /api/users/{userId}/mfa/reset</c>. Each removal is audited naming the administrator and the
/// owner is mailed once. It ends the user's sessions when it removes any.
/// </summary>
internal class Endpoint(
    IDocumentSession session,
    TenantContext tenant,
    IConfiguration configuration,
    IEmailService email,
    ILogger<Endpoint> logger) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Delete("/api/users/{userId}/passkeys");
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

        var rows = await session.Query<PasskeyCredential>().Where(c => c.UserId == req.UserId).ToListAsync(ct);

        await AdminPasskeyRemoval.RemoveAsync(session, email, configuration, logger,
            Resolve<barakoCMS.Infrastructure.Services.ISessionEpochService>(),
            TenantSlugs.Normalise(tenant.Slug), verdict.ActorId, User.FindFirst("Username")?.Value, verdict.Target!, rows,
            req.Reason, barakoCMS.Infrastructure.DeviceContext.From(HttpContext).IpAddress, ct);

        await Send.ResponseAsync(new Response { Removed = rows.Count }, cancellation: ct);
    }
}
