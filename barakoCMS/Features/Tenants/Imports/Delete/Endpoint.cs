using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Tenants.Imports.Delete;

/// <summary>
/// DELETE /api/tenants/{handle}/imports/{id}: cancels an import that is queued or running (platform admin).
/// </summary>
/// <remarks>
/// Answers 200 with the job, which is then Cancelled, including a job whose queue record is gone, so this is also the way
/// out of a lost job. The handle stays Suspended with what was written: erase it, then import again. A job that has
/// finished, failed or been cancelled answers 409 and its record stays until the handle is erased. 404 when the id is not
/// a job of the handle. <c>tenant.import.cancelled</c> is written once to the platform's audit.
/// </remarks>
internal sealed class Endpoint(IQuerySession session, IConfiguration configuration, TenantImportService service)
    : Endpoint<Request, TenantImportResponse>
{
    public override void Configure()
    {
        Delete("/api/tenants/{handle}/imports/{id}");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var access = await TenantImportAccess.CheckAsync(session, User, configuration, req.Handle, ct);
        if (!access.Allowed)
        {
            ThrowError(access.Message!, access.Status);
            return;
        }

        var result = await service.CancelAsync(access.Handle, req.Id, access.ActorId, access.ActorName, ct);
        switch (result.Kind)
        {
            case TenantImportCancelKind.NotFound:
                await Send.NotFoundAsync(ct);
                return;
            case TenantImportCancelKind.Final:
                ThrowError(TenantImportMessages.Finished, 409);
                return;
            case TenantImportCancelKind.Busy:
                ThrowError(TenantImportMessages.CancelBusy, 409);
                return;
            default:
                await Send.ResponseAsync(TenantImportResponse.From(access.Handle, result.Job!), 200, ct);
                return;
        }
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
        RuleFor(r => r.Id).NotEmpty().WithMessage("An import id is needed.");
    }
}
