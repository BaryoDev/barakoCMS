using barakoCMS.Core.Interfaces;
using Marten;

namespace barakoCMS.Features.Content;

/// <summary>Why an update to an entry was not committed, as the status and message the caller is answered with.</summary>
/// <param name="Status">The status code to answer with.</param>
/// <param name="Message">What to tell the caller.</param>
/// <param name="OnVersion">True when the refusal is reported against the request's <c>Version</c> field.</param>
internal sealed record ContentCommitRefusal(int Status, string Message, bool OnVersion);

/// <summary>What <see cref="ContentUpdateCommit.CommitAsync"/> did: the new version and ETag, or the refusal.</summary>
internal sealed record ContentCommitResult(long Version, string? ETag, ContentCommitRefusal? Refusal)
{
    public static ContentCommitResult Refused(int status, string message, bool onVersion = false) =>
        new(0, null, new ContentCommitRefusal(status, message, onVersion));
}

/// <summary>
/// Appends the events of one update to an existing entry and commits them under the concurrency
/// rules of <c>PUT /api/contents/{id}</c>, so every route that rewrites an entry answers a stale
/// write the same way.
/// </summary>
/// <remarks>
/// DECISIONS.md D16. A document type gets Marten's own optimistic concurrency, driven by the
/// <c>If-Match</c> ETag, and <c>Content:Concurrency:Require</c> only decides what happens to a
/// caller that sends none. An event-sourced type is on the expected stream version instead and is
/// refused with 409, because moving a type from last-write-wins to expected-version later is a
/// break clients never handled, and moving the other way breaks nothing (docs/event-sourced-content-types.md).
///
/// A route that read the entry's version before it read the entry (<see cref="VersionOfAsync"/>)
/// passes it as <c>versionAtLoad</c>, and a caller with no <c>If-Match</c> is held to that version.
///
/// Every service passed in must come from the tenant the entry belongs to: the session it reads and
/// writes through is that tenant's partition.
/// </remarks>
internal static class ContentUpdateCommit
{
    private const string StaleMessage = "The content has been modified by another user. Please refresh and try again.";

    public static async Task<ContentCommitResult> CommitAsync(
        IDocumentSession session,
        IContentWriter writer,
        IContentSourcingPolicy sourcing,
        IConfiguration configuration,
        ILogger logger,
        barakoCMS.Models.Content existing,
        IReadOnlyList<object> events,
        long requestVersion,
        string? ifMatch,
        CancellationToken ct,
        Guid? versionAtLoad = null)
    {
        var eventSourced = await sourcing.IsEventSourcedAsync(existing.ContentType, ct);

        // Best-effort early staleness check for a friendly message when the client echoes a Version.
        // Document types only: on an event-sourced type the writer refuses the same request below,
        // and a 412 from here would beat it to the answer.
        var state = await session.Events.FetchStreamStateAsync(existing.Id, ct);
        if (!eventSourced && state != null && requestVersion != 0 && state.Version != requestVersion) // 0 means bypass check
        {
            return ContentCommitResult.Refused(412, StaleMessage, onVersion: true);
        }

        Guid? expectedDocVersion = null;
        if (!eventSourced)
        {
            var precondition = await CheckIfMatchAsync(session, configuration, logger, existing, ifMatch, versionAtLoad, ct);
            if (precondition.Refusal is not null)
            {
                return precondition.Refusal;
            }

            expectedDocVersion = precondition.Expected;
        }

        return await AppendAndSaveAsync(
            session, writer, existing, events, requestVersion, expectedDocVersion, state?.Version ?? 0, eventSourced, ct);
    }

    /// <summary>
    /// The document version of a stored entry. A route that reads it before it reads the entry's data
    /// can pass it as <c>versionAtLoad</c>: a write that lands in between makes the data newer than
    /// the version, which is refused at save, and never older, which would be overwritten.
    /// </summary>
    public static async Task<Guid?> VersionOfAsync(IQuerySession session, barakoCMS.Models.Content entry, CancellationToken ct) =>
        (await session.MetadataForAsync(entry, ct))?.CurrentVersion;

    private sealed record IfMatchOutcome(Guid? Expected, ContentCommitResult? Refusal);

    /// <summary>
    /// The <c>If-Match</c> check of a document type: refuses a value that is not an ETag, a stale
    /// one, and a missing one when <c>Content:Concurrency:Require</c> is on. Otherwise answers the
    /// version the write is to be bound to.
    /// </summary>
    private static async Task<IfMatchOutcome> CheckIfMatchAsync(
        IDocumentSession session, IConfiguration configuration, ILogger logger,
        barakoCMS.Models.Content existing, string? ifMatch, Guid? versionAtLoad, CancellationToken ct)
    {
        Guid? claimedVersion = null;
        if (!string.IsNullOrEmpty(ifMatch))
        {
            if (!ContentETag.TryParse(ifMatch, out var parsed))
            {
                return new IfMatchOutcome(null, ContentCommitResult.Refused(400, "If-Match is not a valid ETag."));
            }

            claimedVersion = parsed;
        }

        var currentMetadata = await session.MetadataForAsync(existing, ct);

        if (claimedVersion is { } claimed && currentMetadata?.CurrentVersion != claimed)
        {
            return new IfMatchOutcome(null, ContentCommitResult.Refused(412, StaleMessage));
        }

        if (claimedVersion is null && configuration.GetValue("Content:Concurrency:Require", false))
        {
            return new IfMatchOutcome(null, ContentCommitResult.Refused(
                428, "If-Match is required to update this content. GET the entry and send its ETag back as If-Match."));
        }

        if (claimedVersion is null)
        {
            // Content:Concurrency:Require is off (the 4.x default), so a caller that sends
            // nothing is not refused, which is the 3.x upgrade path this flag exists to protect.
            // Logged because an operator deciding when to flip the default to true in 5.0 needs
            // to see how many writes still arrive with nothing to check.
            logger.LogWarning(
                "Content:Concurrency:Require is off and accepted a write to {ContentId} with no If-Match.",
                existing.Id);
        }

        // A caller that sent nothing and a route that read the version before it read the entry:
        // the write is bound to that version. MetadataForAsync reads the row again, so the version
        // it answers can be newer than the data this request holds, and binding to it would let a
        // write that landed in between be overwritten without a refusal.
        if (claimedVersion is null && versionAtLoad is { } loaded)
        {
            return new IfMatchOutcome(loaded, null);
        }

        // Bound to what was just read, not to the claimed version. By this point the two are
        // proven equal whenever a version was claimed (the check above refused a mismatch), so
        // using the fresh read either way binds the write to reality rather than to the client's
        // word for it, and covers a caller that sent nothing: without this, a request with no
        // If-Match would fall back to true last-write-wins even against a writer that commits
        // later in this same request, which is exactly the race D16 says "turn on optimistic
        // concurrency" has to catch on its own, independent of what the caller sent.
        return new IfMatchOutcome(currentMetadata?.CurrentVersion, null);
    }

    private static async Task<ContentCommitResult> AppendAndSaveAsync(
        IDocumentSession session, IContentWriter writer, barakoCMS.Models.Content existing,
        IReadOnlyList<object> events, long requestVersion, Guid? expectedDocVersion,
        long versionBefore, bool eventSourced, CancellationToken ct)
    {
        try
        {
            // Atomically append with an optimistic-concurrency guard: Marten records the current
            // stream version now and rejects the commit if another writer advanced the stream first.
            //
            // Version 0 means the client sent none. For a document type that stays a bypass, which
            // is what every client relies on today. For an event-sourced type it is itself a refusal:
            // the stream is the record, so a write that cannot say where the stream was is not a
            // write anyone can reason about.
            await writer.AppendAsync(existing, events, requestVersion == 0 ? null : requestVersion, ct);

            // ORDERING REQUIREMENT, not enforced by the compiler: this call has to stay after the
            // append above and before SaveChangesAsync below, and the expected version has to stay
            // the value read before the writer touched anything. Read it after the append, or
            // compute it from a fresh MetadataForAsync call made here, and the value bound is
            // whatever this same write just produced: the check would compare the write against
            // itself, always match, and never fail. Move this call earlier than the append and it is
            // superseded: the document-mode path of the writer re-loads the document internally to
            // copy committed state onto the caller's instance before its own Store, and that second
            // load is what this has to win against, or the registration is silently discarded before
            // it ever reaches Marten.
            // ContentConcurrencyTests.Two_racing_updates_with_no_version_sent_one_succeeds_one_is_refused
            // turns red when this line is disabled while the rest of that class stays green.
            if (expectedDocVersion is { } expected)
            {
                session.UpdateExpectedVersion(existing, expected);
            }

            await session.SaveChangesAsync(ct);

            // Read the version back rather than deriving it from the state fetched before the
            // append. That state was read before the append, and when the request version is 0 the
            // staleness check is bypassed, so another writer could have advanced the stream in
            // between. Deriving from the stale read then under-reported the version, and the client
            // echoing it back got a spurious 412 on its next update.
            var committed = await session.Events.FetchStreamStateAsync(existing.Id, ct);
            var newVersion = committed?.Version ?? versionBefore + events.Count;

            string? etag = null;
            if (!eventSourced)
            {
                var newMetadata = await session.MetadataForAsync(existing, ct);
                if (newMetadata is not null)
                {
                    etag = ContentETag.Format(newMetadata.CurrentVersion);
                }
            }

            return new ContentCommitResult(newVersion, etag, null);
        }
        catch (StaleContentException ex)
        {
            return ContentCommitResult.Refused(409, ex.Message, onVersion: true);
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex)
            || ex.GetType().Name.Contains("UnexpectedMaxEventId"))
        {
            return ContentCommitResult.Refused(412, StaleMessage, onVersion: true);
        }
    }
}
