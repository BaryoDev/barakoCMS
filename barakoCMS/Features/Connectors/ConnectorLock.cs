using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Connectors;

/// <summary>
/// A transaction-scoped lock on one connector slug of one tenant, so create, update, delete,
/// restore, erase and a configuration apply of the same slug run one after another.
/// </summary>
/// <remarks>
/// Each of them reads the connector and writes it back. Without this, an update that loaded the
/// connector before a delete committed stores it back live, and a restore racing an erase can
/// restore what was erased. The lock is taken before the read and held to the end of the save, so
/// the read sees what the one ahead of it left. An advisory lock rather than a version column on
/// the document, like the tenant settings row and the workflow definition: it needs no new column,
/// so no migration, and a second writer waits and then answers on what it finds.
/// </remarks>
internal static class ConnectorLock
{
    /// <summary>
    /// Takes the slug's lock. A save that grants fields passes the list it sends, and the field change
    /// lock of each type it names is taken first.
    /// </summary>
    /// <remarks>
    /// A config apply holds the type locks of its types section and then asks for connector locks, so
    /// a route that took the connector lock first and the type locks second would wait on an apply
    /// that waits on it. Every path takes type locks, lowest name first, and then connector locks.
    /// </remarks>
    internal static async Task TakeAsync(
        IDocumentSession session, string slug, CancellationToken ct, IEnumerable<string>? grants = null)
    {
        await ConnectorGrantRules.LockTypesAsync(session, grants, ct);
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, Key(session.TenantId, slug));
    }

    /// <summary>Takes the slug's lock, then reads the live connector, so the read sees what the writer ahead left.</summary>
    internal static async Task<Connector?> LoadLiveAsync(
        IDocumentSession session, string slug, CancellationToken ct, IEnumerable<string>? grants = null)
    {
        await TakeAsync(session, slug, ct, grants);
        return await session.Query<Connector>().Live().FirstOrDefaultAsync(c => c.Slug == slug, ct);
    }

    internal static string Key(string tenantId, string slug) =>
        $"barakocms:connector:{tenantId}:{slug.ToLowerInvariant()}";
}
