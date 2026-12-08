using barakoCMS.Infrastructure.Audit;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.UserGroups;

/// <summary>Removing a deleted user group for good, the one way the erase route and the retention sweep both do it.</summary>
internal static class UserGroupErasure
{
    /// <summary>
    /// Queues the delete of the group and the <c>usergroup.erased</c> audit row. The caller saves, so
    /// the two commit together.
    /// </summary>
    internal static Task QueueEraseAsync(
        IDocumentSession session, string tenantSlug, UserGroup group, Guid? actorId, string? actorName, string? reason, CancellationToken ct)
    {
        session.Delete(group);

        var metadata = new Dictionary<string, object> { ["name"] = group.Name };
        if (reason is not null) metadata["reason"] = reason;

        return AuditLog.RecordAsync(session, tenantSlug, "usergroup.erased", actorId, actorName,
            targetType: "UserGroup", targetId: group.Id.ToString(), metadata: metadata, ct: ct);
    }
}
