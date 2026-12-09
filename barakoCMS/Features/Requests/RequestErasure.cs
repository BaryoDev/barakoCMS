using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using Marten;
using System.Security.Claims;

namespace barakoCMS.Features.Requests;

/// <summary>Removing a request definition for good, or freeing the slug a deleted one holds.</summary>
internal static class RequestErasure
{
    /// <summary>
    /// The whole erase: queues the delete of the request and the <c>request.erased</c> audit row. The
    /// erase route and the retention sweep both call this. The caller holds the slug's lock and saves.
    /// </summary>
    internal static Task EraseAsync(
        IDocumentSession session, string tenantSlug, RequestDefinition request, ClaimsPrincipal user, string? reason, CancellationToken ct)
    {
        session.Delete(request);

        return RecordAsync(session, tenantSlug, "request.erased", request, user,
            reason is null ? null : new Dictionary<string, object> { ["reason"] = reason }, ct);
    }

    /// <summary>
    /// Frees a slug a deleted request still holds, so a new request can take it, as it always could
    /// after a delete. Queues the delete of the deleted request and the audit row, and returns
    /// whether there was one. The caller stores the new request, under a fresh id, and saves once,
    /// so the erase and the take commit together. Relies on Marten keeping queue order, as the same
    /// step for a connector does, so call this before storing the request.
    /// </summary>
    internal static async Task<bool> ReleaseDeletedSlugAsync(
        IDocumentSession session, string tenantSlug, string slug, ClaimsPrincipal user, CancellationToken ct)
    {
        var deleted = await session.Query<RequestDefinition>().FirstOrDefaultAsync(r => r.Slug == slug && r.DeletedAt != null, ct);
        if (deleted is null) return false;

        session.Delete(deleted);
        await RecordAsync(session, tenantSlug, "request.erased", deleted, user, new Dictionary<string, object> { ["reason"] = "slug reused" }, ct);

        return true;
    }

    /// <summary>Queues an audit row for a delete, a restore or an erase of a request.</summary>
    internal static Task RecordAsync(
        IDocumentSession session, string tenantSlug, string action, RequestDefinition request, ClaimsPrincipal user,
        Dictionary<string, object>? extra, CancellationToken ct)
    {
        var metadata = new Dictionary<string, object> { ["slug"] = request.Slug };
        foreach (var (key, value) in extra ?? []) metadata[key] = value;

        return AuditLog.RecordAsync(session, tenantSlug, action, ActingCaller.IdOf(user),
            user.FindFirst("Username")?.Value,
            targetType: nameof(RequestDefinition), targetId: request.Id.ToString(),
            metadata: metadata, ct: ct);
    }
}
