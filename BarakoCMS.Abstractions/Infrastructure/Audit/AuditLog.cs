using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Audit;

/// <summary>
/// Records one <see cref="AuditEvent"/> into a Marten session and chains it to the tenant's most
/// recent entry. The caller owns the transaction (call <c>SaveChangesAsync</c>) — same convention as
/// <c>PreviewToken</c> and Diagnostics'
/// <c>ClientErrorRecorder</c>, so an audit record commits atomically with the action it describes.
///
/// Known limitation: the "previous entry" lookup and this entry's insert are not one atomic
/// operation, so two audit-worthy actions racing in the same tenant at the same instant could both
/// read the same previous hash and chain off it, producing two entries with the same
/// <see cref="AuditEvent.PrevHash"/>. That breaks the single-linked-list shape (detectable as a fork,
/// not silently accepted) but does not lose either entry. Real serialization would need a
/// per-tenant advisory lock, which this "S"-sized feature doesn't take on.
/// </summary>
public static class AuditLog
{
    /// <summary>
    /// Records an entry once under an id the caller chose, for a writer that may run twice for one event.
    /// The log is append-only: when an entry with the id exists nothing is written and the answer is
    /// false, so a second writer never replaces the first entry or breaks the chain. The entry is
    /// inserted, not stored, so two writers that race fail on the key and not by overwriting.
    /// </summary>
    /// <returns>True when the entry was staged, false when one with the id was there already.</returns>
    public static async Task<bool> RecordOnceAsync(
        IDocumentSession session,
        Guid id,
        string tenantSlug,
        string action,
        Guid? actorUserId,
        string? actorUsername,
        string? targetType = null,
        string? targetId = null,
        Dictionary<string, object>? metadata = null,
        string? ipAddress = null,
        CancellationToken ct = default)
    {
        if (await session.LoadAsync<AuditEvent>(id, ct) is not null
            || session.PendingChanges.AllChangedFor<AuditEvent>().Any(e => e.Id == id))
        {
            return false;
        }

        await RecordCoreAsync(session, id, tenantSlug, action, actorUserId, actorUsername, targetType, targetId, metadata, ipAddress, ct);
        return true;
    }

    public static Task RecordAsync(
        IDocumentSession session,
        string tenantSlug,
        string action,
        Guid? actorUserId,
        string? actorUsername,
        string? targetType = null,
        string? targetId = null,
        Dictionary<string, object>? metadata = null,
        string? ipAddress = null,
        CancellationToken ct = default) =>
        RecordCoreAsync(session, null, tenantSlug, action, actorUserId, actorUsername, targetType, targetId, metadata, ipAddress, ct);

    private static async Task RecordCoreAsync(
        IDocumentSession session,
        Guid? id,
        string tenantSlug,
        string action,
        Guid? actorUserId,
        string? actorUsername,
        string? targetType,
        string? targetId,
        Dictionary<string, object>? metadata,
        string? ipAddress,
        CancellationToken ct)
    {
        // An entry this session stored and has not saved yet is the newest, and a query cannot see
        // it. Chaining off the stored one instead would give two entries of one save the same parent.
        var previous = session.PendingChanges.AllChangedFor<AuditEvent>()
                           .Where(e => e.TenantSlug == tenantSlug)
                           .MaxBy(e => e.CreatedAt)
                       ?? await session.Query<AuditEvent>()
                           .Where(e => e.TenantSlug == tenantSlug)
                           .OrderByDescending(e => e.CreatedAt)
                           .FirstOrDefaultAsync(ct);

        var prevHash = previous?.Hash ?? AuditChain.GenesisHash;
        // Cut at the microsecond Postgres stores, so the stored text and the audit cursor agree exactly.
        var now = DateTime.UtcNow;
        var createdAt = new DateTime(now.Ticks - now.Ticks % 10, now.Kind);
        var hash = AuditChain.ComputeHash(prevHash, tenantSlug, action, actorUserId, targetType, targetId, createdAt);

        var entry = new AuditEvent
        {
            Id = id ?? Guid.NewGuid(),
            TenantSlug = tenantSlug,
            Action = action,
            ActorUserId = actorUserId,
            ActorUsername = actorUsername,
            TargetType = targetType,
            TargetId = targetId,
            Metadata = metadata,
            IpAddress = ipAddress,
            CreatedAt = createdAt,
            PrevHash = prevHash,
            Hash = hash,
        };

        // A caller's own id is inserted, so a second writer fails on the key and cannot overwrite the entry.
        if (id is null)
        {
            session.Store(entry);
        }
        else
        {
            session.Insert(entry);
        }
    }
}
