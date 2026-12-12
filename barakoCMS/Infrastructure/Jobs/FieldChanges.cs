using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Validation;
using barakoCMS.Events;
using barakoCMS.Features.Blocks.Bindings;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Logging;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Infrastructure.Jobs;

/// <summary>Runs a <see cref="FieldChange"/> on the job queue.</summary>
internal sealed class FieldChangeCommand : ICommand
{
    public string TenantId { get; set; } = string.Empty;

    public Guid ChangeId { get; set; }
}

/// <remarks>
/// Built from the root container on a worker, so it opens its own session for the tenant the
/// command names. A failure is written onto the change and thrown again, so the queue retries it;
/// whatever batches committed before it stay done.
/// </remarks>
internal sealed class FieldChangeCommandHandler(
    IDocumentStore store, IConfiguration configuration, ILogger<FieldChangeCommandHandler> logger)
    : ICommandHandler<FieldChangeCommand>
{
    public async Task ExecuteAsync(FieldChangeCommand command, CancellationToken ct)
    {
        try
        {
            await FieldChanges.RunAsync(store, configuration, command.TenantId, command.ChangeId, maxBatches: null, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await FieldChanges.RecordErrorAsync(store, command.TenantId, command.ChangeId, e, logger, ct);

            // The queue stores what is thrown as the job's error, so what it gets is the reason.
            throw new FieldChangeFailure(FieldChanges.ErrorReason(e));
        }
    }
}

/// <summary>
/// What a failed field change job throws. Its message is the reason the change stores, and it has no
/// inner exception, so the queue's record of the job and whatever logs the thrown exception carry
/// the reason and nothing more. The failure's own stack trace is logged by <see cref="FieldChanges.RecordErrorAsync"/>.
/// </summary>
internal sealed class FieldChangeFailure(string reason) : Exception(reason);

/// <summary>
/// A recompute could not rewrite one entry. Thrown out of a batch so its session is dropped
/// unsaved: the writer stages an entry before it checks it, and a refused write ejects the whole
/// session, so nothing in that session can be trusted to commit.
/// </summary>
internal sealed class EntryFailure(Guid entryId, Exception inner) : Exception("An entry could not be rewritten.", inner)
{
    public Guid EntryId { get; } = entryId;
}

/// <summary>The steps of a field change and how each one rewrites a batch of entries.</summary>
/// <remarks>
/// Every step is idempotent over an entry: running a batch twice leaves it as running it once did.
/// So a run that died after an entry's write committed and before the cursor moved does no harm
/// when it is run again, and the cursor and the entries commit in one transaction anyway.
/// </remarks>
internal static class FieldChanges
{
    public const int BatchSize = 200;

    internal enum Work
    {
        CopyToNewName,
        Define,
        DropOldName,
        Convert,
        DropField,
        SearchText,
        Recompute,
    }

    /// <summary>The steps a change runs, in order.</summary>
    /// <remarks>
    /// A rename copies every value to the new name while readers still read the old one, switches
    /// the definition, then drops the old name. A remove takes the field off the definition first,
    /// so nobody reads it, then drops the values. A sensitivity change follows the rule its endpoint
    /// always had: raising rebuilds the search text before the definition changes, lowering after.
    /// A rollup adds a recount at the new level, which goes the other way: lowering recounts first,
    /// when the new value counts fewer entries and a stricter reader only sees an undercount, and
    /// raising recounts last, once readers are already held to the new level.
    /// </remarks>
    public static IReadOnlyList<Work> Plan(FieldChange change) => change.Kind switch
    {
        FieldChangeKind.Rename => [Work.CopyToNewName, Work.Define, Work.DropOldName],
        FieldChangeKind.Convert => [Work.Convert, Work.Define],
        FieldChangeKind.Remove => [Work.Define, Work.DropField],
        FieldChangeKind.Sensitivity when change.CountsRollup => change.DefinitionFirst
            ? [Work.Recompute, Work.Define, Work.SearchText]
            : [Work.SearchText, Work.Define, Work.Recompute],
        FieldChangeKind.Sensitivity => change.DefinitionFirst ? [Work.Define, Work.SearchText] : [Work.SearchText, Work.Define],
        FieldChangeKind.Recompute => [Work.Recompute],
        _ => throw new InvalidOperationException($"No plan for a {change.Kind} change."),
    };

    /// <summary>
    /// How long the job of a change the request runs itself waits before it starts. It finds the
    /// change completed and does nothing, unless the request was cut short.
    /// </summary>
    public static readonly TimeSpan InlineGrace = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Stores a new change and queues the job that runs it, both on <paramref name="session"/>, so
    /// they commit with the request's other writes or not at all. Returns the change already running
    /// on the type instead, storing nothing, when there is one.
    /// </summary>
    /// <remarks>
    /// The check and the store sit under a transaction lock on the type, held until the request's
    /// session commits, so two requests cannot both find the type free and both start a change.
    /// With <paramref name="inlineWhenSmall"/>, a change that fits in one batch is the request's to
    /// run, and its job waits <see cref="InlineGrace"/> as the safety net for a request that stops.
    /// </remarks>
    public static async Task<FieldChange?> StartAsync(IDocumentSession session, FieldChange change, CancellationToken ct, bool inlineWhenSmall = false)
    {
        var lowered = change.ContentType.ToLower();
        await LockTypeAsync(session, change.ContentType, ct);
        if (await RunningAsync(session, change.ContentType, ct) is { } running)
        {
            return running;
        }

        change.Id = Guid.NewGuid();
        change.State = FieldChangeState.Running;
        change.StartedAt = change.UpdatedAt = DateTimeOffset.UtcNow;
        change.Total = change.EntryIds is { } ids
            ? await session.Query<Content>().CountAsync(c => c.ContentType.ToLower() == lowered && ids.Contains(c.Id), ct)
            : await session.Query<Content>().CountAsync(c => c.ContentType.ToLower() == lowered, ct);
        session.Store(change);

        DateTime? executeAfter = inlineWhenSmall && RunsInline(change) ? DateTime.UtcNow.Add(InlineGrace) : null;
        using (JobEnqueue.On(session))
        {
            await new FieldChangeCommand { TenantId = session.TenantId, ChangeId = change.Id }.QueueJobAsync(executeAfter, ct: ct);
        }

        return null;
    }

    /// <summary>
    /// Takes the lock a change to the type starts under, held until the session's transaction ends.
    /// </summary>
    /// <remarks>
    /// A writer that reads what a change rewrites, checks no change is running and then stores, takes
    /// it first: no change can start between its check and its commit, and one that committed before
    /// the lock was taken is found running. Read the type after taking it, not before, or a change
    /// that ran to completion in between is missed. The key names the tenant, as a type is per tenant.
    /// </remarks>
    public static async Task LockTypeAsync(IDocumentSession session, string contentType, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, TypeLockKey(session.TenantId, contentType));
    }

    /// <summary>The text the type's lock is hashed from. The key names the tenant, as a type is per tenant.</summary>
    internal static string TypeLockKey(string tenantId, string contentType) =>
        $"barakocms:field-change:{tenantId}:{barakoCMS.Core.ContentTypeName.Normalize(contentType)}";

    /// <summary>
    /// Takes the same lock as <see cref="LockTypeAsync"/> shared, held until the session's transaction ends.
    /// </summary>
    /// <remarks>
    /// For a write that reads the type's lifecycle and then puts an entry in a state. Writers share
    /// the lock, so they do not wait on each other, and a change to the type or its lifecycle takes
    /// the exclusive one and waits for every writer in flight. Read the type after taking it, so a
    /// write never lands in a state a committed change removed. It joins the transaction the session
    /// already has, and opens one only when there is none. Call it before any hook runs: a hook may
    /// take an advisory lock of its own, and a move takes this lock first and then runs the same
    /// hooks, so every writer asks in that order.
    /// </remarks>
    public static async Task LockTypeSharedAsync(IDocumentSession session, string contentType, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock_shared(hashtextextended(?, 0))", ct, TypeLockKey(session.TenantId, contentType));
    }

    /// <summary>The type's definition, read after <see cref="LockTypeSharedAsync"/> so a committed edit is seen.</summary>
    public static async Task<ContentTypeDefinition?> LockAndReadAsync(IDocumentSession session, string contentType, CancellationToken ct)
    {
        await LockTypeSharedAsync(session, contentType, ct);
        return await session.Query<ContentTypeDefinition>().FirstNamedAsync(contentType, ct);
    }

    /// <summary>
    /// Takes <see cref="LockTypeAsync"/> on each type, lowest normalized name first, the order a
    /// config apply takes its locks in. A save of several types asks for them here before it reads
    /// anything, so it cannot wait on a type while holding another that a second save waits for.
    /// </summary>
    public static async Task LockTypesExclusiveAsync(IDocumentSession session, IEnumerable<string> contentTypes, CancellationToken ct)
    {
        foreach (var type in contentTypes.Select(barakoCMS.Core.ContentTypeName.Normalize).Distinct().Order(StringComparer.Ordinal))
            await LockTypeAsync(session, type, ct);
    }

    /// <summary>
    /// Takes <see cref="LockTypeSharedAsync"/> on each type, lowest normalized name first, the order
    /// ContentTypeConfigProvider takes its exclusive locks in. A write over several types asks for
    /// them here before it stages anything, so it cannot wait on a type while holding another that
    /// a change to the types is waiting for.
    /// </summary>
    public static async Task LockTypesSharedAsync(IDocumentSession session, IEnumerable<string> contentTypes, CancellationToken ct)
    {
        foreach (var type in contentTypes.Select(barakoCMS.Core.ContentTypeName.Normalize).Distinct().Order(StringComparer.Ordinal))
            await LockTypeSharedAsync(session, type, ct);
    }

    /// <summary>
    /// Takes the exclusive lock on <paramref name="own"/> and the shared lock on each of the others,
    /// all in lowest normalized name first order, so two saves that point at each other cannot wait on
    /// one another's second lock.
    /// </summary>
    public static async Task LockTypesAsync(IDocumentSession session, string own, IEnumerable<string> others, CancellationToken ct)
    {
        var ownKey = barakoCMS.Core.ContentTypeName.Normalize(own);
        var names = others.Select(barakoCMS.Core.ContentTypeName.Normalize).Append(ownKey).Distinct().Order(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (name == ownKey)
                await LockTypeAsync(session, name, ct);
            else
                await LockTypeSharedAsync(session, name, ct);
        }
    }

    /// <summary>
    /// Takes each lock of <paramref name="plan"/> in the order the plan lists them (lowest normalized
    /// name first), exclusive or shared as it says. The one pass a save of several types takes
    /// before it reads anything, so its later lock calls only re-take what the transaction holds.
    /// </summary>
    public static async Task LockPlanAsync(IDocumentSession session, IEnumerable<TypeLock> plan, CancellationToken ct)
    {
        foreach (var typeLock in plan.OrderBy(l => l.Name, StringComparer.Ordinal))
        {
            if (typeLock.Exclusive)
            {
                await LockTypeAsync(session, typeLock.Name, ct);
            }
            else
            {
                await LockTypeSharedAsync(session, typeLock.Name, ct);
            }
        }
    }

    /// <summary>Whether a change is small enough for the request that asked for it to run.</summary>
    public static bool RunsInline(FieldChange change) => change.Total <= BatchSize;

    /// <summary>The refusal for a write or an edit to a type while <paramref name="running"/> runs on it.</summary>
    public static string Busy(FieldChange running) =>
        $"'{running.ContentType}' has a field change running ({running.Id}). Try again when it completes.";

    /// <summary>The refusal the content validator gives a write to a type while <paramref name="running"/> runs on it.</summary>
    public static string WritesWait(FieldChange running) =>
        $"'{running.ContentType}' has a field change running ({running.Id}). Writes to it resume when the change completes.";

    /// <summary>The change running on a type, if any. Entry writes to the type wait for it.</summary>
    public static Task<FieldChange?> RunningAsync(IQuerySession session, string contentType, CancellationToken ct)
    {
        var lowered = contentType.ToLower();

        // A real session always answers a query; a test double built on a mock may hand back null,
        // and a session that cannot read the changes has none running. ContentUniqueness reads the
        // type's rules the same way, on the same writer path.
        var changes = session.Query<FieldChange>();
        return changes is null
            ? Task.FromResult<FieldChange?>(null)
            : changes.FirstOrDefaultAsync(c => c.ContentType.ToLower() == lowered && c.State == FieldChangeState.Running, ct);
    }

    /// <summary>
    /// Runs a change until it completes, or for at most <paramref name="maxBatches"/> batches, and
    /// returns it as it stands.
    /// </summary>
    /// <remarks>
    /// A recompute entry that cannot be rewritten ends its batch's session unsaved. The next pass
    /// writes the entries before it, records it as skipped and moves the cursor onto it, in one
    /// commit, and the run carries on. A pass that fails does not count as a batch. Each pass
    /// either commits progress or fails on an entry before the last one that failed, so it ends.
    /// </remarks>
    public static async Task<FieldChange?> RunAsync(
        IDocumentStore store, IConfiguration configuration, string tenant, Guid id, int? maxBatches, CancellationToken ct,
        int batchSize = BatchSize)
    {
        EntryFailure? failure = null;
        for (var batches = 0; maxBatches is null || batches < maxBatches;)
        {
            FieldChange? change;
            try
            {
                change = await RunPassAsync(store, configuration, tenant, id, failure, batchSize, ct);
            }
            catch (EntryFailure next)
            {
                failure = next;
                continue;
            }

            failure = null;
            batches++;
            if (change is not { State: FieldChangeState.Running })
            {
                return change;
            }
        }

        await using var read = store.QuerySession(tenant);
        return await read.LoadAsync<FieldChange>(id, ct);
    }

    /// <summary>One batch, or the pass that skips <paramref name="failure"/>, in a session of its own.</summary>
    private static async Task<FieldChange?> RunPassAsync(
        IDocumentStore store, IConfiguration configuration, string tenant, Guid id, EntryFailure? failure, int batchSize,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession(tenant);
        var change = await LoadForBatchAsync(session, id, ct);
        if (change is not { State: FieldChangeState.Running })
        {
            return change;
        }

        if (failure is null)
        {
            await StepAsync(session, configuration, change, batchSize, ct);
        }
        else
        {
            await SkipAsync(session, configuration, change, failure, ct);
        }

        return change;
    }

    /// <summary>
    /// Whether an exception from rewriting one entry is that entry's own failure, so a recompute
    /// skips it. A stopped or timed out run, a database or Marten command error, a lost concurrency
    /// check (anywhere in the chain) and a uniqueness check that could not finish are not: the
    /// queue retries them, as it does every failure of another kind of change.
    /// </summary>
    internal static bool IsEntryFailure(Exception error)
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            var transient = e is OperationCanceledException or TimeoutException
                or System.Data.Common.DbException
                or Marten.Exceptions.MartenCommandException
                or Marten.Exceptions.ExistingStreamIdCollisionException
                or ContentUniquenessException { IsInProgress: true };
            if (transient || ConcurrencyConflict.Is(e))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Why an entry was skipped: the exception type, and the rule's name for a uniqueness failure.
    /// Never the message or a value.
    /// </summary>
    internal static string SkipReason(Exception error)
    {
        var cause = error is EntryFailure { InnerException: { } inner } ? inner : error;
        var reason = cause is ContentUniquenessException u
            ? $"{nameof(ContentUniquenessException)} (rule '{u.Rule}')"
            : cause.GetType().Name;
        return reason.Length > 200 ? reason[..200] : reason;
    }

    /// <summary>
    /// The change a batch is about to run, read under the type's lock when it can be abandoned, so
    /// an abandon that committed first is seen and one that comes after waits for the batch.
    /// </summary>
    /// <remarks>
    /// Only a recompute is abandoned, so only its batches take the lock. It is read again after the
    /// lock is taken, since a lightweight session keeps nothing, and a batch that saved a change an
    /// abandon had already moved would otherwise be refused by the concurrency check only.
    /// </remarks>
    private static async Task<FieldChange?> LoadForBatchAsync(IDocumentSession session, Guid id, CancellationToken ct)
    {
        var change = await session.LoadAsync<FieldChange>(id, ct);
        if (change is not { Kind: FieldChangeKind.Recompute, State: FieldChangeState.Running })
        {
            return change;
        }

        await LockTypeAsync(session, change.ContentType, ct);
        return await session.LoadAsync<FieldChange>(id, ct);
    }

    /// <summary>Whether a job for the change is queued or running on the job queue.</summary>
    public static Task<bool> HasLiveJobAsync(IQuerySession session, Guid changeId, CancellationToken ct)
    {
        var id = changeId.ToString();
        return session.Query<JobRecord>().AnyAsync(
            j => (j.State == JobState.Pending || j.State == JobState.Running) && j.CommandJson.Contains(id), ct);
    }

    /// <summary>The longest <c>FieldChange.Error</c>, in characters.</summary>
    internal const int ErrorMaxLength = 1000;

    /// <summary>
    /// What is stored about why a change stopped: the exception type, the SQLSTATE of a database
    /// error (also one a wrapper carries) and the rule's name for a uniqueness failure. Never the
    /// message.
    /// </summary>
    internal static string ErrorReason(Exception error)
    {
        var cause = error is EntryFailure { InnerException: { } inner } ? inner : error;
        var type = cause.GetType().Name;
        type = type.Length > 200 ? type[..200] : type;
        for (var e = cause; e is not null; e = e.InnerException)
        {
            if (e is Npgsql.PostgresException { SqlState: { Length: > 0 } state })
            {
                return $"{type} (SQLSTATE {state})";
            }

            if (e is ContentUniquenessException u)
            {
                const string open = " (rule '";
                const string close = "')";
                var room = ErrorMaxLength - type.Length - open.Length - close.Length;
                var rule = u.Rule.Length > room ? u.Rule[..room] : u.Rule;
                if (rule.Length > 0 && char.IsHighSurrogate(rule[^1]) && rule.Length < u.Rule.Length)
                {
                    rule = rule[..^1];
                }

                return type + open + rule + close;
            }
        }

        return type;
    }

    private static readonly System.Text.RegularExpressions.Regex ReasonShape = new(
        @"^[\w`]+( \(SQLSTATE \w+\)| \(rule '[\s\S]*'\))?\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The error of a stored change as a route may serve it. A row stored before the error was a
    /// reason holds the exception type, a colon and more, so only the type is kept of it.
    /// </summary>
    internal static string? ServedError(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || ReasonShape.IsMatch(stored))
        {
            return stored;
        }

        var cut = stored.IndexOf(':');
        var kept = cut < 0 ? stored : stored[..cut];
        return kept.Length > ErrorMaxLength ? kept[..ErrorMaxLength] : kept;
    }

    /// <summary>
    /// Stops the change with <see cref="ErrorReason"/> as its error, and logs the reason at the level
    /// a failed job attempt is logged at.
    /// </summary>
    public static async Task RecordErrorAsync(
        IDocumentStore store, string tenant, Guid id, Exception error, ILogger logger, CancellationToken ct)
    {
        var reason = ErrorReason(error);
        logger.LogWarning(
            "Field change {ChangeId} in tenant {Tenant} failed: {Reason}{NewLine}{Stack}",
            id, LogSafe.Value(tenant), LogSafe.Value(reason), Environment.NewLine,
            barakoCMS.Infrastructure.Security.LogSafe.Text(error.StackTrace, 4000));
        await using var session = store.LightweightSession(tenant);
        if (await session.LoadAsync<FieldChange>(id, ct) is { } change)
        {
            change.Error = reason;
            change.UpdatedAt = DateTimeOffset.UtcNow;
            session.Store(change);
            await session.SaveChangesAsync(ct);
        }
    }

    /// <summary>One batch of the current step, or the step's end, committed with the progress it made.</summary>
    private static async Task StepAsync(
        IDocumentSession session, IConfiguration configuration, FieldChange change, int batchSize, CancellationToken ct)
    {
        var plan = Plan(change);
        var now = DateTimeOffset.UtcNow;
        change.UpdatedAt = now;
        change.Error = null;

        var lowered = change.ContentType.ToLower();

        // An account-owned type is not stored in the tenant, and a backfill of its formula runs once
        // per tenant. The other kinds change a type the tenant stores, and write it back.
        var definition = change.Kind == FieldChangeKind.Recompute
            ? await AccountContentTypes.ResolveAsync(session, change.ContentType, ct)
            : await session.Query<ContentTypeDefinition>().FirstOrDefaultAsync(d => d.Name.ToLower() == lowered, ct);
        if (change.Step >= plan.Count || definition is null)
        {
            await CompleteAsync(session, change, now, ct);
            return;
        }

        var work = plan[change.Step];
        if (work == Work.Define)
        {
            await DefineStepAsync(session, definition, change, now, ct);
            return;
        }

        var batch = await EntriesOf(session, change).OrderBy(c => c.Id).Take(batchSize).ToListAsync(ct);
        if (batch.Count == 0)
        {
            NextStep(change);
            session.Store(change);
            await session.SaveChangesAsync(ct);
            return;
        }

        await WriteEntriesAsync(session, configuration, change, work, definition, batch, ct);
        change.Cursor = batch[^1].Id;
        session.Store(change);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The entries of the change's type the current step still has to visit: the ones the change
    /// names when it is a retry, past the cursor when it has one.
    /// </summary>
    private static IQueryable<Content> EntriesOf(IQuerySession session, FieldChange change)
    {
        var lowered = change.ContentType.ToLower();
        IQueryable<Content> query = session.Query<Content>().Where(c => c.ContentType.ToLower() == lowered);
        if (change.EntryIds is { } ids)
        {
            query = query.Where(c => ids.Contains(c.Id));
        }

        if (change.Cursor is { } cursor)
        {
            query = query.Where(c => c.Id > cursor);
        }

        return query;
    }

    /// <summary>Finishes the change: completed, or completed with skips and the audit event that says so.</summary>
    private static async Task CompleteAsync(IDocumentSession session, FieldChange change, DateTimeOffset now, CancellationToken ct)
    {
        change.CompletedAt = now;
        change.State = change.SkippedCount > 0 ? FieldChangeState.CompletedWithSkips : FieldChangeState.Completed;
        if (change.State == FieldChangeState.CompletedWithSkips)
        {
            // Ids and counts only: no entry's value or failure message is read or written here.
            await AuditLog.RecordAsync(session, TenantScopes.SlugFor(session.TenantId), "contenttype.field_change.completed_with_skips",
                change.RequestedBy == Guid.Empty ? null : change.RequestedBy, null,
                targetType: nameof(FieldChange), targetId: change.Id.ToString(),
                metadata: new Dictionary<string, object>
                {
                    ["contentType"] = change.ContentType,
                    ["field"] = change.Field,
                    ["kind"] = change.Kind.ToString(),
                    ["processed"] = change.Processed,
                    ["total"] = change.Total,
                    ["skippedCount"] = change.SkippedCount,
                    ["skippedIds"] = (change.Skipped ?? []).Select(k => k.EntryId.ToString()).ToList(),
                }, ct: ct);
        }

        session.Store(change);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Runs before each entry of a batch is rewritten, inside the guard that turns a recompute
    /// entry's failure into a skip. A test throws from it to make one entry fail, since no
    /// stored value makes the formulas or the writer throw.
    /// </summary>
    internal static Func<Content, CancellationToken, Task>? BeforeEntryForTests { get; set; }

    /// <summary>
    /// Rewrites the batch's entries in order. A recompute entry that fails comes out as an
    /// <see cref="EntryFailure"/>, with the batch's session to be dropped; any other failure, and
    /// any other kind of change, throws as it always did.
    /// </summary>
    private static async Task WriteEntriesAsync(
        IDocumentSession session, IConfiguration configuration, FieldChange change, Work work, ContentTypeDefinition definition,
        IReadOnlyList<Content> batch, CancellationToken ct)
    {
        var rollups = await RollupValuesAsync(session, work, change, definition, batch, ct);
        var writer = new ContentWriter(session, new ContentSourcingPolicyService(session), configuration) { WritesForFieldChange = true };
        foreach (var content in batch)
        {
            try
            {
                if (BeforeEntryForTests is { } hook)
                {
                    await hook(content, ct);
                }

                if (Rewrite(work, change, definition, content, rollups?.GetValueOrDefault(content.Id)) is { } @event)
                {
                    await writer.AppendAsync(content, @event, ct);

                    // A rename touches an entry twice; it is counted once, when its old name goes. A
                    // rollup's recount is counted with the search text step.
                    if (work != Work.CopyToNewName && !(work == Work.Recompute && change.Kind == FieldChangeKind.Sensitivity))
                    {
                        change.Processed++;
                    }
                }
            }
            catch (Exception e) when (change.Kind == FieldChangeKind.Recompute && IsEntryFailure(e))
            {
                throw new EntryFailure(content.Id, e);
            }
        }
    }

    /// <summary>
    /// Writes the entries of the dropped batch that come before the failed one, records the failed
    /// one as skipped and moves the cursor onto it, in one commit. The change was read under the
    /// type's lock, so nothing wrote to the type between the batch and this pass.
    /// </summary>
    /// <remarks>
    /// Another run may have passed the entry in the meantime, and then there is nothing to do. An
    /// entry before the failed one that fails now comes out as its own <see cref="EntryFailure"/>,
    /// and the run skips that one first.
    /// </remarks>
    private static async Task SkipAsync(
        IDocumentSession session, IConfiguration configuration, FieldChange change, EntryFailure failure, CancellationToken ct)
    {
        var failed = failure.EntryId;
        var definition = await AccountContentTypes.ResolveAsync(session, change.ContentType, ct);
        var ahead = change.Cursor is { } at
            ? await session.Query<Content>().AnyAsync(c => c.Id == failed && c.Id > at, ct)
            : await session.Query<Content>().AnyAsync(c => c.Id == failed, ct);
        if (definition is null || !ahead)
        {
            return;
        }

        var before = await EntriesOf(session, change).Where(c => c.Id < failed).OrderBy(c => c.Id).ToListAsync(ct);
        if (before.Count > 0)
        {
            await WriteEntriesAsync(session, configuration, change, Work.Recompute, definition, before, ct);
        }

        var now = DateTimeOffset.UtcNow;
        change.SkippedCount++;
        change.Skipped ??= [];
        if (change.Skipped.Count < FieldChange.MaxSkipped)
        {
            change.Skipped.Add(new FieldChangeSkip { EntryId = failed, Reason = SkipReason(failure), At = now });
        }

        change.Cursor = failed;
        change.UpdatedAt = now;
        change.Error = null;
        session.Store(change);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The rollup values a recompute writes with the entries: all of the type's, or for a sensitivity
    /// change, the changed field's counted at the level the change takes it to.
    /// </summary>
    private static async Task<Dictionary<Guid, Dictionary<string, object?>>?> RollupValuesAsync(
        IDocumentSession session, Work work, FieldChange change, ContentTypeDefinition definition, IReadOnlyList<Content> batch, CancellationToken ct)
    {
        if (work != Work.Recompute)
        {
            return null;
        }

        var ids = batch.Select(c => c.Id).ToList();
        return change.Kind == FieldChangeKind.Sensitivity
            ? await Rollups.RollupRecompute.ValuesAsync(session, definition, ids, ct, change.Field, change.ToSensitivity)
            : await Rollups.RollupRecompute.ValuesAsync(session, definition, ids, ct);
    }

    /// <summary>The definition step, with the block bindings a rename carries, committed with the step's progress.</summary>
    private static async Task DefineStepAsync(
        IDocumentSession session, ContentTypeDefinition definition, FieldChange change, DateTimeOffset now, CancellationToken ct)
    {
        Define(definition, change);
        if (change.Kind == FieldChangeKind.Rename)
        {
            // In the step's commit, so a binding never names a field the type does not declare.
            await BindingFields.RenameAsync(session, definition.Name, change.Field, change.NewName!, ct);
        }

        definition.UpdatedAt = now;
        session.Store(definition);
        NextStep(change);
        session.Store(change);
        await session.SaveChangesAsync(ct);
    }

    private static void NextStep(FieldChange change)
    {
        change.Step++;
        change.Cursor = null;
    }

    /// <summary>The event that rewrites one entry for a step, or null when the entry needs nothing.</summary>
    private static object? Rewrite(
        Work work, FieldChange change, ContentTypeDefinition definition, Content content, Dictionary<string, object?>? rollups = null)
    {
        var data = new Dictionary<string, object>(content.Data);
        var oldKey = KeyOf(data, change.Field);
        var occurredAt = DateTime.UtcNow;

        switch (work)
        {
            case Work.CopyToNewName when oldKey is not null && data[oldKey] is not null && KeyOf(data, change.NewName!) is null:
                data[change.NewName!] = data[oldKey];
                return new ContentFieldChanged(content.Id, change.Field, data, content.SearchText, change.RequestedBy, occurredAt);

            case Work.DropOldName when oldKey is not null && !string.Equals(oldKey, change.NewName, StringComparison.Ordinal):
                if (KeyOf(data, change.NewName!) is null)
                {
                    data[change.NewName!] = data[oldKey];
                }

                data.Remove(oldKey);
                return new ContentFieldChanged(content.Id, change.Field, data, content.SearchText, change.RequestedBy, occurredAt);

            case Work.DropField when oldKey is not null:
                data.Remove(oldKey);
                return new ContentFieldChanged(content.Id, change.Field, data, SearchText(content, definition, data), change.RequestedBy, occurredAt);

            case Work.Convert when oldKey is not null && data[oldKey] is not null:
                var converted = FieldConversion.Convert(data[oldKey], change);
                if (converted is null)
                {
                    data.Remove(oldKey);
                }
                else if (SameJson(converted, data[oldKey]))
                {
                    return null;
                }
                else
                {
                    data[oldKey] = converted;
                }

                return new ContentFieldChanged(content.Id, change.Field, data, SearchText(content, definition, data), change.RequestedBy, occurredAt);

            case Work.SearchText when content.SearchText is not null:
                var rebuilt = SearchText(content, definition, content.Data, change);
                return string.Equals(rebuilt, content.SearchText, StringComparison.Ordinal)
                    ? null
                    : new ContentFieldSensitivityChanged(
                        content.Id, change.Field, change.FromSensitivity ?? SensitivityLevel.Public,
                        change.ToSensitivity ?? SensitivityLevel.Public, rebuilt, change.RequestedBy, occurredAt);

            case Work.Recompute:
                // The values the entry would be written with now, nothing else touched. A rollup is
                // set before the computed fields that read it.
                SetRollups(data, rollups);
                ComputedFields.Apply(definition.Fields, data);
                return SameJson(data, content.Data)
                    ? null
                    : new ContentFieldChanged(content.Id, change.Field, data, SearchText(content, definition, data), change.RequestedBy, occurredAt);

            default:
                return null;
        }
    }

    private static void SetRollups(Dictionary<string, object> data, Dictionary<string, object?>? rollups)
    {
        foreach (var (name, value) in rollups ?? [])
        {
            var key = KeyOf(data, name) ?? name;
            if (value is null)
                data.Remove(key);
            else
                data[key] = value;
        }
    }

    /// <summary>
    /// The search text the entry's Public fields make, as the sensitivity endpoint always built it,
    /// with the changed field at the level the change takes it to. Null stays null: an entry never
    /// indexed is not indexed here.
    /// </summary>
    internal static string? SearchText(
        Content content, ContentTypeDefinition definition, IReadOnlyDictionary<string, object> data, FieldChange? sensitivity = null)
    {
        if (content.SearchText is null)
        {
            return null;
        }

        var publicFields = barakoCMS.Core.Validation.PublicFields.SearchTextNames(
            definition.Fields, sensitivity?.Field, sensitivity?.ToSensitivity);

        return string.Join(
            ' ',
            data.Where(kv => publicFields.Contains(kv.Key))
                .Select(kv => kv.Value?.ToString())
                .Where(v => !string.IsNullOrWhiteSpace(v)));
    }

    /// <summary>What the definition step does to the type, by kind.</summary>
    private static void Define(ContentTypeDefinition definition, FieldChange change)
    {
        // Thrown rather than skipped: a change completing without its definition step would report
        // a sensitivity raise or a rename that never happened.
        var field = definition.Fields.FieldNamed(change.Field)
            ?? throw new InvalidOperationException($"'{definition.Name}' has no field '{change.Field}' left to change.");

        switch (change.Kind)
        {
            case FieldChangeKind.Rename:
                field.Name = change.NewName!;
                FieldNames.Rename(definition, change.Field, change.NewName!);
                break;
            case FieldChangeKind.Remove:
                definition.Fields.Remove(field);
                break;
            case FieldChangeKind.Convert:
                FieldConversion.Retype(field, change);
                break;
            case FieldChangeKind.Sensitivity:
                field.Sensitivity = change.ToSensitivity ?? field.Sensitivity;
                field.VisibleToRoles = change.VisibleToRoles ?? new List<string>();
                field.Mask = change.Mask ?? FieldMask.Default;
                break;
        }
    }

    /// <summary>
    /// The computed fields whose formula is new or different in <paramref name="after"/>. Only a rule
    /// that holds an expression counts, so a type of <c>Fn</c> rules is saved as it always was.
    /// </summary>
    internal static List<string> ChangedFormulas(IEnumerable<FieldDefinition>? before, IEnumerable<FieldDefinition> after)
    {
        string Key(ComputedDefinition? c) => c is null ? string.Empty : JsonSerializer.Serialize(c);

        var held = (before ?? []).Where(f => f is not null).ToList();
        return after
            .Where(f => f is { Computed: { } c } && ComputedFields.HasExpression(c))
            .Where(f => held.FirstOrDefault(h => string.Equals(h.Name, f.Name, StringComparison.OrdinalIgnoreCase)) is not { } was
                || Key(was.Computed) != Key(f.Computed))
            .Select(f => f.Name)
            .ToList();
    }

    /// <summary>
    /// Starts the backfill for a type whose formulas changed, on <paramref name="session"/>, so it
    /// commits with the definition. Null when nothing needs it or it was started; the change already
    /// running on the type when there is one, which the caller refuses.
    /// </summary>
    /// <remarks>A type with no entries has nothing to rewrite, and starts no job.</remarks>
    public static async Task<FieldChange?> RecomputeAsync(
        IDocumentSession session, ContentTypeDefinition definition, IEnumerable<FieldDefinition>? before, Guid requestedBy, CancellationToken ct)
    {
        var changed = ChangedFormulas(before, definition.Fields).Concat(Rollups.RollupRecompute.Changed(before, definition.Fields)).ToList();
        return changed.Count == 0 ? null : await StartRecomputeAsync(session, definition.Name, changed[0], requestedBy, ct);
    }

    /// <summary>Starts a recompute of the type's entries, or null when it has none.</summary>
    private static async Task<FieldChange?> StartRecomputeAsync(
        IDocumentSession session, string contentType, string field, Guid requestedBy, CancellationToken ct)
    {
        var lowered = contentType.ToLower();
        if (!await session.Query<Content>().AnyAsync(c => c.ContentType.ToLower() == lowered, ct))
        {
            return null;
        }

        return await StartAsync(
            session, new FieldChange { ContentType = contentType, Field = field, Kind = FieldChangeKind.Recompute, RequestedBy = requestedBy }, ct);
    }

    /// <summary>The key the data holds a field under, matched ignoring case as every reader matches it.</summary>
    internal static string? KeyOf(IReadOnlyDictionary<string, object> data, string field) =>
        data.Keys.FirstOrDefault(k => string.Equals(k, field, StringComparison.OrdinalIgnoreCase));

    private static bool SameJson(object a, object b) =>
        System.Text.Json.Nodes.JsonNode.DeepEquals(JsonSerializer.SerializeToNode(a), JsonSerializer.SerializeToNode(b));
}
