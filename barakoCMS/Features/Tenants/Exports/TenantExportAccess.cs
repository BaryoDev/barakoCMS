using System.Security.Claims;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Tenants.Exports;

/// <summary>
/// Who may use the export routes, checked again on every call, download included. The same rule as the tenant
/// erase: the capability has to come from the caller's own global roles, so a SuperAdmin membership inside the
/// tenant, and the tenant's own admin, are refused.
/// </summary>
internal static class TenantExportAccess
{
    /// <summary>The caller and the tenant a request is for, or why it is refused.</summary>
    internal sealed record Result(int Status, string? Message, string Handle, Guid ActorId, string? ActorName)
    {
        public bool Allowed => Status == 0;
    }

    public static async Task<Result> CheckAsync(
        IQuerySession session, ClaimsPrincipal user, IConfiguration configuration, string rawHandle, CancellationToken ct)
    {
        if (!await PlatformScope.HoldsGloballyAsync(session, user, configuration, SystemCapabilities.ManageTenants, ["SuperAdmin"], ct))
        {
            return Refused(403, PlatformScope.DeploymentWideMessage);
        }

        var handle = (rawHandle ?? string.Empty).Trim().ToLowerInvariant();
        if (handle == Tenant.DefaultSlug)
        {
            return Refused(400, "The default tenant cannot be exported this way.");
        }

        if (!TenantHandles.IsValidHandle(handle))
        {
            return Refused(400, "handle is not a valid tenant handle.");
        }

        if (await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == handle, ct) is not { Status: not TenantStatus.Erased })
        {
            return Refused(404, null);
        }

        Guid.TryParse(user.FindFirst("UserId")?.Value, out var actorId);
        return new Result(0, null, handle, actorId, user.FindFirst("Username")?.Value);
    }

    private static Result Refused(int status, string? message) => new(status, message, string.Empty, Guid.Empty, null);
}

/// <summary>A job as the routes answer it. Counts and names only: nothing of a row, and no path on disk.</summary>
internal sealed class TenantExportResponse
{
    public Guid Id { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public bool IncludeAudit { get; init; }

    /// <summary>True when the tenant was Suspended or Archived for the whole run. False means rows may have changed while it was read.</summary>
    public bool Consistent { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public long EstimatedBytes { get; init; }
    public long BytesWritten { get; init; }
    public long? ArchiveBytes { get; init; }
    public string? ArchiveSha256 { get; init; }

    /// <summary>A fixed sentence about a failure or a retry. Never an exception's text.</summary>
    public string? Message { get; init; }

    public long RowsDone { get; init; }
    public long RowsTotal { get; init; }
    public int MissingFiles { get; init; }
    public List<TenantExportSourceStatus> Sources { get; init; } = [];

    public static TenantExportResponse From(string handle, TenantExportJob job) => new()
    {
        Id = job.Id,
        Handle = handle,
        State = job.State.ToString(),
        IncludeAudit = job.IncludeAudit,
        Consistent = job.Consistent,
        CreatedAt = job.CreatedAt,
        FinishedAt = job.FinishedAt,
        ExpiresAt = job.ExpiresAt,
        EstimatedBytes = job.EstimatedBytes,
        BytesWritten = job.BytesWritten,
        ArchiveBytes = job.ArchiveBytes,
        ArchiveSha256 = job.ArchiveSha256,
        Message = job.Message,
        RowsDone = job.Sources.Where(s => s.Written).Sum(s => s.Done),
        RowsTotal = job.Sources.Where(s => s.Written).Sum(s => s.Total),
        MissingFiles = job.MissingCount,
        Sources = [.. job.Sources.Select(s => new TenantExportSourceStatus
        {
            Name = s.Name, Written = s.Written, Reason = s.Reason, Total = s.Total, Done = s.Done, Finished = s.Finished,
        })],
    };
}

internal sealed class TenantExportSourceStatus
{
    public string Name { get; init; } = string.Empty;

    /// <summary>False for a source the export does not write. <see cref="Reason"/> says why, and <see cref="Total"/> still counts its rows.</summary>
    public bool Written { get; init; }

    public string? Reason { get; init; }
    public long Total { get; init; }
    public long Done { get; init; }
    public bool Finished { get; init; }
}
