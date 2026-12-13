using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Tenants.Imports.Get;

/// <summary>
/// GET /api/tenants/{handle}/imports/{id}: the state of one import: phase, rows done and total per source, what is
/// skipped and a fixed message (platform admin).
/// </summary>
/// <remarks>The job is read from the handle named in the route, so the id of another handle's import answers 404.</remarks>
internal sealed class Endpoint(IQuerySession session, IConfiguration configuration, TenantImportService service)
    : Endpoint<Request, TenantImportResponse>
{
    public override void Configure()
    {
        Get("/api/tenants/{handle}/imports/{id}");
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

        if (await service.FindAsync(access.Handle, req.Id, ct) is not { } job)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await Send.ResponseAsync(TenantImportResponse.From(access.Handle, job), 200, ct);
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
