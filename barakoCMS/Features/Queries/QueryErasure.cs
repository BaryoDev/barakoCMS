using barakoCMS.Infrastructure.Audit;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Queries;

/// <summary>Removing a deleted saved query for good, the one way the erase route and the retention sweep both do it.</summary>
internal static class QueryErasure
{
    /// <summary>
    /// Queues the delete of the query and the <c>query.erased</c> audit row. The caller saves, so the
    /// two commit together. A reason is recorded on the row when the erase was not a person's call.
    /// </summary>
    internal static Task QueueEraseAsync(
        IDocumentSession session, string tenantSlug, QueryDefinition query, Guid? actorId, string? actorName, string? reason, CancellationToken ct)
    {
        session.Delete(query);

        var metadata = new Dictionary<string, object> { ["slug"] = query.Slug };
        if (reason is not null) metadata["reason"] = reason;

        return AuditLog.RecordAsync(session, tenantSlug, "query.erased", actorId, actorName,
            targetType: nameof(QueryDefinition), targetId: query.Id.ToString(), metadata: metadata, ct: ct);
    }
}
