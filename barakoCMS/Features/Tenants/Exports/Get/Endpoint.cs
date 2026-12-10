using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Tenants.Exports.Get;

/// <summary>
/// GET /api/tenants/{handle}/exports/{id}: the state of one export: rows done and total per source, bytes, when the
/// archive expires, its SHA-256 and, on a failure, a fixed message (platform admin).
/// </summary>
/// <remarks>The job is read from the tenant named in the route, so the id of another tenant's export answers 404.</remarks>
internal sealed class Endpoint(IQuerySession session, IConfiguration configuration, TenantExportService service)
    : Endpoint<Request, TenantExportResponse>
{
    public override void Configure()
    {
        Get("/api/tenants/{handle}/exports/{id}");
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

        await Send.ResponseAsync(TenantExportResponse.From(access.Handle, job), 200, ct);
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
