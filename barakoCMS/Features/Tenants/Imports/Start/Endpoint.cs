using barakoCMS.Features.Tenants.Imports.Check;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Tenants.Imports.Start;

/// <summary>
/// POST /api/tenants/{handle}/imports: starts a job that writes the rows of a checked export archive into the handle,
/// and makes the caller its administrator when every row is in (platform admin).
/// </summary>
/// <remarks>
/// <para>
/// Answers 202 with the job. The handle is claimed Suspended, which nothing serves, and goes live only when the job
/// completes. 400 for a bad file name or a link, the default tenant and a handle that is not valid, 404 for a file that is
/// not there, 403 for a caller without <c>manage_tenants</c> from their own global roles.
/// </para>
/// <para>
/// 409 when nothing was claimed: the import is not configured; another start holds the
/// start lock; an import is queued or running anywhere on the deployment (one at a time); the handle is taken or being
/// erased, or an erase holds its lock; this deployment could not erase the handle later, which is how a failed import is
/// recovered; or this host refuses the archive, in which case the body is the plan the check route gives, so every refusal
/// shows. It takes no idempotency replay: a start with a used key runs again and answers 409 for the handle it took.
/// One audit row, <c>tenant.import.requested</c>, is written to the platform's audit in the claim's own save.
/// </para>
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal sealed class Endpoint(IQuerySession session, IConfiguration configuration, TenantImportStarter starter)
    : Endpoint<Request, TenantImportResponse>
{
    public override void Configure()
    {
        Post("/api/tenants/{handle}/imports");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Claims("UserId");
        Description(b => b
            .Produces<TenantImportResponse>(202)
            .Produces(404)
            .Produces(409));
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var access = await TenantImportAccess.CheckAsync(session, User, configuration, req.Handle, ct);
        if (!access.Allowed)
        {
            ThrowError(access.Message!, access.Status);
            return;
        }

        var result = await starter.StartAsync(access, req.File, req.EnableWorkflows ?? false, ct, req.ImportMembers ?? false);
        switch (result.Kind)
        {
            case TenantImportStartKind.NoFile:
                await Send.NotFoundAsync(ct);
                return;
            case TenantImportStartKind.BadFile:
                ThrowError(result.Message!, 400);
                return;
            case TenantImportStartKind.Refused:
                ThrowError(result.Message!, 409);
                return;
            case TenantImportStartKind.Plan:
                await HttpContext.Response.SendAsync(result.Plan!, 409, cancellation: ct);
                return;
            default:
                await Send.ResponseAsync(TenantImportResponse.From(access.Handle, result.Job!), 202, ct);
                return;
        }
    }
}

internal sealed class Request
{
    /// <summary>The handle the archive is imported into. Taken from the route.</summary>
    public string Handle { get; set; } = string.Empty;

    /// <summary>The bare name of an archive in <c>Tenants:Import:Directory</c>.</summary>
    public string File { get; set; } = string.Empty;

    /// <summary>Keep the exported <c>Enabled</c> of workflow definitions and collection syncs. Off by default, so they arrive disabled.</summary>
    public bool? EnableWorkflows { get; set; }

    /// <summary>Import the members of the archive as accounts and memberships of the handle. Off by default, so they are listed and skipped.</summary>
    public bool? ImportMembers { get; set; }
}

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
        RuleFor(r => r.File)
            .NotEmpty().WithMessage("file is needed.")
            .Must(TenantImportOptions.IsValidFileName)
            .WithMessage("file must be a bare .zip name of letters, digits, dot, dash and underscore, at most 200 characters.");
    }
}
