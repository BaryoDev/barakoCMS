using Marten;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Infrastructure.Erasure;

/// <summary>Removes a content item and its history, irrecoverably.</summary>
public interface IContentEraser
{
    /// <summary>
    /// Queues the erasure of an item on the caller's session, returning false when it was not there.
    /// Throws when the deployment's mode has no erasure path.
    /// </summary>
    /// <remarks>
    /// Deliberately does not commit. The caller writes the audit entry and saves once, so the
    /// deletion and the record of it land in the same transaction. Committing here instead left a
    /// window where the content was irrecoverably gone and the audit save could still fail, which
    /// for this operation in particular is the worst possible half-state: unprovable erasure.
    /// </remarks>
    Task<bool> QueueEraseAsync(Guid contentId, CancellationToken ct);
}

/// <summary>
/// Erasure by removing the stream. See DECISIONS.md D9 for why this is the default mode.
/// </summary>
/// <remarks>
/// This is a delete below Marten's API, which is deliberate rather than lazy.
/// <c>CompactStreamAsync</c> is the API that looks right and is not: it requires a registered
/// aggregation projection, which this project does not have for <c>Content</c> because the read
/// model is written by <c>IContentWriter</c> in the same transaction, and even with one it replaces
/// the events with a snapshot of current state, which is the data an erasure is removing.
/// <c>ArchiveStream</c> is softer still: it sets a flag and leaves every byte in place.
///
/// One transaction, in this order: events, stream, document. An interruption partway must not leave
/// a stream whose events are gone, because that reads as corruption rather than erasure.
///
/// Deleting rows leaves the remaining sequences monotonic, so the projection daemon's high-water
/// mark does not move and nothing is reprocessed or skipped. That is asserted by a test rather than
/// assumed, because a quietly stopped projection is a failure this project has already had.
/// </remarks>
public sealed class ContentEraser(
    IDocumentSession session,
    ErasureOptions options,
    ILogger<ContentEraser> logger,
    IEnumerable<barakoCMS.Core.Interfaces.IContentErasureCascade>? cascades = null) : IContentEraser
{
    public async Task<bool> QueueEraseAsync(Guid contentId, CancellationToken ct)
    {
        if (options.Mode == ErasureMode.None)
        {
            throw new InvalidOperationException(
                "This deployment runs Erasure:Mode=None, which has no erasure path.");
        }

        var content = await session.LoadAsync<Models.Content>(contentId, ct);
        if (content is null)
        {
            return false;
        }

        // Queued on the session, not run on its connection. Marten already has a transaction open
        // there, so opening another throws, and more importantly this way the three deletes and the
        // document removal commit together: an interruption partway must not leave a stream whose
        // events are gone, because that reads as corruption rather than erasure.
        //
        // One statement, as a data-modifying CTE, and both alternatives are ruled out rather than
        // unconsidered. mt_events has a foreign key to mt_streams, so the events must go first, and
        // Marten does not guarantee the order of queued commands against each other or against
        // document operations: queued separately, this passed in isolation and failed in the full
        // suite. Marten also refuses a command containing ';', so the two deletes cannot be
        // sequenced in one string either.
        //
        // The CTE gives both properties: one statement, events removed before the stream row, and
        // the foreign key checked once at the end of it.
        //
        // Marten adds the tenant to its own statements and not to this one. An id alone is not enough:
        // a synced entry's id is derived from its type and key, so two tenants can hold the same one.
        //
        // Marten's placeholder is ?, not a named parameter, and each occurrence takes its own value.
        var schema = session.DocumentStore.Options.Events.DatabaseSchemaName;
        session.QueueSqlCommand(
            $"with erased_events as (delete from {schema}.mt_events where tenant_id = ? and stream_id = ? returning stream_id) "
            + $"delete from {schema}.mt_streams where tenant_id = ? and id = ?",
            session.TenantId, contentId, session.TenantId, contentId);
        session.Delete(content);

        // The header this entry counted toward is marked, so its rollups lose it in this commit.
        await Rollups.RollupMarks.NoteAsync(session, Rollups.EntryFacts.Of(content), null, ct);

        // The entry's share links and preview tokens go with it. Once the entry is gone they open
        // nothing, and no route could list or revoke them.
        session.DeleteWhere<Models.SiteShareLink>(l => l.EntryId == contentId);

        foreach (var cascade in cascades ?? [])
        {
            await cascade.QueueAsync(session, contentId, content.ContentType, ct);
        }

        // The id only, never the content. A log line about an erasure that quotes what was erased is
        // not an erasure. Logged on queueing rather than on commit, which is a small imprecision
        // accepted so that this stays free of transaction control; the caller's save is what makes
        // it true.
        logger.LogInformation("Erasing content {ContentId}: events, stream and document", contentId);

        return true;
    }
}
