using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Tenants.Exports.Start;

/// <summary>
/// POST /api/tenants/{handle}/exports: starts a job that writes every row the tenant's data list counts, and
/// its file bytes, into one archive (platform admin).
/// </summary>
/// <remarks>
/// Answers 202 with the job. 404 for an unknown or erased handle, 400 for the default tenant, 409 when
/// the export is not configured, when an export of the tenant or too many are queued or running, when
/// the list of where the tenant's data lives names a table it cannot speak for, when an erase has started, or
/// when the estimate is over the cap or the free space. The request is recorded in the tenant's audit before
/// any work starts.
/// </remarks>
internal sealed class Endpoint(IQuerySession session, IConfiguration configuration, TenantExportService service)
    : Endpoint<Request, TenantExportResponse>
{
    public override void Configure()
    {
        Post("/api/tenants/{handle}/exports");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var access = await TenantExportAccess.CheckAsync(session, User, configuration, req.Handle, ct);
        if (!access.Allowed)
        {
            await RefuseAsync(access, ct);
            return;
        }

        var result = await service.StartAsync(access.Handle, req.IncludeAudit ?? false, access.ActorId, access.ActorName, ct);
        switch (result.Kind)
        {
            case TenantExportKind.NotFound:
                await Send.NotFoundAsync(ct);
                return;
            case TenantExportKind.Refused:
                ThrowError(result.Message!, 409);
                return;
            default:
                await Send.ResponseAsync(TenantExportResponse.From(access.Handle, result.Job!), 202, ct);
                return;
        }
    }

    private async Task RefuseAsync(TenantExportAccess.Result access, CancellationToken ct)
    {
        if (access.Status == 404)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        ThrowError(access.Message!, access.Status);
    }
}

internal sealed class Request
{
    /// <summary>The handle of the tenant to export.</summary>
    public string Handle { get; set; } = string.Empty;

    /// <summary>Write the audit log too. Off by default: it holds other people's addresses and actions, and it cannot be replayed on import.</summary>
    public bool? IncludeAudit { get; set; }
}

internal sealed class Validator : Validator<Request>
{
    public Validator() => RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
}
