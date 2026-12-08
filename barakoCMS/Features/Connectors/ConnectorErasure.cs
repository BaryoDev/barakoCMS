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
    /// could after a delete. The deleted connector's secrets are erased and its row id is handed
    /// back for the new connector to reuse, so the row is replaced in place and the slug's unique
    /// index never sees two rows. Returns null when nothing deleted holds the slug. The caller
    /// stores the new connector and saves once.
    /// </summary>
    internal static async Task<Guid?> TakeDeletedSlugAsync(
        IDocumentSession session, string tenantSlug, string slug, ClaimsPrincipal user, string? actorName, CancellationToken ct)
    {
        var deleted = await session.Query<Connector>().FirstOrDefaultAsync(c => c.Slug == slug && c.DeletedAt != null, ct);
        if (deleted is null) return null;

        var secrets = await session.Query<ConnectorSecret>()
            .Where(s => s.ConnectorId == deleted.Id)
            .ToListAsync(ct);

        foreach (var secret in secrets) session.Delete(secret);

        await ConnectorGate.AuditAsync(session, tenantSlug, "connector.purged", deleted, user,
            extra: new Dictionary<string, object> { ["reason"] = "slug reused" }, ct: ct, actorName: actorName);

        return deleted.Id;
    }
}
