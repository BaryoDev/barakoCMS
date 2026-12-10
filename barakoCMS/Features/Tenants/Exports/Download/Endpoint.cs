using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Tenants.Exports.Download;

/// <summary>
/// GET /api/tenants/{handle}/exports/{id}/download: streams the finished archive (platform admin).
/// </summary>
/// <remarks>
/// Authorised again on every call. 404 for a job of another tenant or none, 409 until the export has finished,
/// 410 once it is expired or its file is gone. The file is sent as it is on disk, with a fixed content type and a
/// file name built from the validated handle, and with no Range support. Each download is recorded in the
/// tenant's audit before the body starts.
/// </remarks>
internal sealed class Endpoint(
    IQuerySession session, IConfiguration configuration, TenantExportService service, TimeProvider clock)
    : Endpoint<Request>
{
    public override void Configure()
    {
        Get("/api/tenants/{handle}/exports/{id}/download");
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

        if (job.State != TenantExportState.Completed && job.State != TenantExportState.Expired)
        {
            ThrowError("The export has not finished, so there is no archive yet.", 409);
            return;
        }

        if (job.State == TenantExportState.Completed && job.ExpiresAt is { } expires && expires <= clock.GetUtcNow())
        {
            job = await service.ExpireAsync(access.Handle, job, TenantExportMessages.Expired, ct);
        }

        if (job.State == TenantExportState.Expired || service.OpenArchive(access.Handle, job) is not { } archive)
        {
            ThrowError(TenantExportMessages.Expired, 410);
            return;
        }

        await using (archive)
        {
            await service.RecordDownloadAsync(access.Handle, job, access.ActorId, access.ActorName, ct);
            var response = HttpContext.Response;
            response.ContentType = "application/zip";
            response.ContentLength = archive.Length;
            response.Headers.ContentDisposition = $"attachment; filename=\"{access.Handle}.tenant-export.zip\"";
            response.Headers.CacheControl = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers.AcceptRanges = "none";
            await archive.CopyToAsync(response.Body, ct);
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
        RuleFor(r => r.Id).NotEmpty().WithMessage("An export id is needed.");
    }
}
