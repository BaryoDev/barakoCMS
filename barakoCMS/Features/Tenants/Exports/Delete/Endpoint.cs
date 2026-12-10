using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Tenants.Exports.Delete;

/// <summary>
/// DELETE /api/tenants/{handle}/exports/{id}: removes the archive and marks the export Expired. On an export that is
/// still queued or running it cancels it (platform admin).
/// </summary>
internal sealed class Endpoint(IQuerySession session, IConfiguration configuration, TenantExportService service)
    : Endpoint<Request, TenantExportResponse>
{
    internal const string CancelledMessage = "The export was removed by an operator.";

    public override void Configure()
    {
        Delete("/api/tenants/{handle}/exports/{id}");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var access = await TenantExportAccess.CheckAsync(session, User, configuration, req.Handle, ct);
        if (!access.Allowed)
        {
            if (access.Status == 404)
            {
                await Send.NotFoundAsync(ct);
                return;
            }

            ThrowError(access.Message!, access.Status);
            return;
        }

        if (await service.FindAsync(access.Handle, req.Id, ct) is not { } job)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var expired = await service.ExpireAsync(access.Handle, job, CancelledMessage, ct);
        await Send.ResponseAsync(TenantExportResponse.From(access.Handle, expired), 200, ct);
    }
}

internal sealed class Request
{
    public string Handle { get; set; } = string.Empty;

    public Guid Id { get; set; }
}

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
        RuleFor(r => r.Id).NotEmpty().WithMessage("An export id is needed.");
    }
}
