using barakoCMS.Models;
using Marten;
using System.Security.Claims;

namespace barakoCMS.Features.Connectors;

/// <summary>Removing a connector for good, which takes the secrets it kept with it.</summary>
internal static class ConnectorErasure
{
    /// <summary>
    /// Queues the delete of every secret a connector holds and of the connector itself. The caller
    /// saves, so the secrets and the connector go in one commit.
    /// </summary>
    internal static async Task QueueEraseAsync(IDocumentSession session, Connector connector, CancellationToken ct)
    {
        var secrets = await session.Query<ConnectorSecret>()
            .Where(s => s.ConnectorId == connector.Id)
            .ToListAsync(ct);

        foreach (var secret in secrets) session.Delete(secret);
        session.Delete(connector);
    }

    /// <summary>
    /// Frees a slug a deleted connector still holds, so a new connector can take it, as it always
    /// could after a delete. Queues the delete of the deleted connector and its secrets and the
    /// audit row, and returns whether there was one. The caller stores the new connector, under a
    /// fresh id, and saves once, so the erase and the take commit together. Relies on Marten keeping
    /// queue order, as the same step for a role does, so call this before storing the connector.
    /// </summary>
    internal static async Task<bool> ReleaseDeletedSlugAsync(
        IDocumentSession session, string tenantSlug, string slug, ClaimsPrincipal user, string? actorName, CancellationToken ct)
    {
        var deleted = await session.Query<Connector>().FirstOrDefaultAsync(c => c.Slug == slug && c.DeletedAt != null, ct);
        if (deleted is null) return false;

        await QueueEraseAsync(session, deleted, ct);
        await ConnectorGate.AuditAsync(session, tenantSlug, "connector.erased", deleted, user,
            extra: new Dictionary<string, object> { ["reason"] = "slug reused" }, ct: ct, actorName: actorName);

        return true;
    }
}
