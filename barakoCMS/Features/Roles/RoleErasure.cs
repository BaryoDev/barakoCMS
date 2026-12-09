using barakoCMS.Infrastructure.Audit;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Roles;

/// <summary>Removing a deleted role for good, the one way the erase route and the retention sweep both do it.</summary>
internal static class RoleErasure
{
    /// <summary>
    /// Queues the delete of the role and the <c>role.erased</c> audit row. The caller saves, so the
    /// two commit together. A reason is recorded on the row when the erase was not a person's call.
    /// </summary>
    internal static async Task QueueEraseAsync(
        IDocumentSession session, string tenantSlug, Role role, Guid? actorId, string? actorName, string? reason, CancellationToken ct)
    {
        session.Delete(role);

        var metadata = RoleAudit.Describe(RoleAudit.Of(role));
        if (reason is not null) metadata["reason"] = reason;

        await AuditLog.RecordAsync(session, tenantSlug, "role.erased", actorId, actorName,
            targetType: "Role", targetId: role.Id.ToString(), metadata: metadata, ct: ct);
    }
}
