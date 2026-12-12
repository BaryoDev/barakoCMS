using System.Security.Claims;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>Whether a handle can take an import: free, a tombstone, being erased, or a tenant that is there.</summary>
internal enum TenantImportHandleState
{
    Free,
    Erased,
    BeingErased,
    Taken,
}

/// <summary>
/// Who may use the import routes, checked on every call. The rule of the export, except that the tenant does not
/// have to exist: an import is for a handle that is free. The capability has to come from the caller's own global
/// roles, so a SuperAdmin membership inside a tenant, and a tenant's own admin, are refused.
/// </summary>
internal static class TenantImportAccess
{
    /// <summary>The caller and the handle a request is for, or why it is refused.</summary>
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
            return Refused(400, "The default tenant cannot be imported into.");
        }

        if (!TenantHandles.IsValidHandle(handle))
        {
            return Refused(400, "handle is not a valid tenant handle.");
        }

        Guid.TryParse(user.FindFirst("UserId")?.Value, out var actorId);
        return new Result(0, null, handle, actorId, user.FindFirst("Username")?.Value);
    }

    /// <summary>The state of a handle by the rules <c>POST /api/tenants/import</c> uses before it claims one.</summary>
    public static async Task<TenantImportHandleState> StateOfAsync(IQuerySession session, string handle, CancellationToken ct)
    {
        var existing = await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == handle, ct);
        if (existing is null)
        {
            return TenantImportHandleState.Free;
        }

        if (existing.Erasure is not null && (existing.Status != TenantStatus.Erased || existing.Erasure.CompletedAt is null))
        {
            return TenantImportHandleState.BeingErased;
        }

        return existing.Status != TenantStatus.Erased ? TenantImportHandleState.Taken : TenantImportHandleState.Erased;
    }

    private static Result Refused(int status, string message) => new(status, message, string.Empty, Guid.Empty, null);
}
