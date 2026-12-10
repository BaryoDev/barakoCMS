using System.Diagnostics;
using barakoCMS.Core;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Models;
using BarakoCMS.AI.Features;
using FastEndpoints;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.AI;

/// <summary>
/// What a <see cref="ReindexRunner"/> run needs besides the job: the backend, the table and the clock.
/// <paramref name="BatchDeadline"/> is how long the backend may take for one batch, or null for no limit.
/// </summary>
internal sealed record ReindexContext(
    IDocumentStore Store, IEmbeddingClient Embed, VectorSearch Search, string Model, TimeProvider Clock, ILogger Logger, int BatchSize,
    TimeSpan? BatchDeadline = null);

/// <summary>
/// Runs a <see cref="ReindexJob"/>: a batch of entries after the job's cursor is read, embedded with no session open,
/// and written together with the moved cursor in one transaction. A job that stopped anywhere goes on from its cursor.
/// </summary>
/// <remarks>
/// Entries are read in id order, a type at a time. A batch is written only when the job's cursor is still where the
/// batch read it, under a lock on the job, so two runs of one job cannot both write a batch and no entry is indexed
/// twice. The write reads the entries' visibility again, so an entry that was unpublished or hidden while the backend
/// was embedding it is not stored. The ranking checks visibility itself in any case.
/// </remarks>
internal static class ReindexRunner
{
    internal const int DefaultBatchSize = 50;

    internal const string RetryMessage = "A batch failed. The reindex will be tried again from where it stopped.";
    internal const string NoVectorsMessage = "The embedding backend gave no vector for any entry of a batch.";
    internal const string NotConfiguredMessage = "No embedding backend is configured.";
    internal const string TimedOutMessage = "A batch took too long. The reindex will be tried again from where it stopped.";

    /// <summary>How long a queued run waits to be picked up before it is dropped.</summary>
    internal static readonly TimeSpan QueueLifetime = TimeSpan.FromHours(24);

    /// <summary>A job that has not moved for this long is taken for dead, so it does not hold the tenant's one place for a reindex forever.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    private enum BatchEnd
    {
        More,
        Finished,
    }

    /// <summary>Where a batch starts, what it reads and where the job stands after it.</summary>
    private sealed record Plan(
        int ReadTypeIndex, Guid ReadCursor, int NextTypeIndex, ContentTypeDefinition? Definition, List<Content> Items);

    /// <summary>How long one run works before it queues itself again: half the queue's lease.</summary>
    public static TimeSpan SliceBudget(IConfiguration configuration) =>
        TimeSpan.FromSeconds(Math.Max(1, JobOptions.FromConfiguration(configuration).LeaseSeconds / 2));

    public enum StartOutcome
    {
        /// <summary>A new job was stored and queued.</summary>
        Started,

        /// <summary>A job for the same scope is already running, and that one is answered.</summary>
        Joined,

        /// <summary>A job for another scope is running. One reindex runs per tenant.</summary>
        Busy,

        /// <summary>The content type does not exist.</summary>
        UnknownType,
    }

    public sealed record StartResult(StartOutcome Outcome, ReindexJob? Job);

    /// <summary>
    /// Starts the job in <paramref name="session"/>: stores it and queues its run, committed by the one save, or none
    /// of it. The check for a running job and the start are under one lock on the tenant, so two requests at once
    /// start one job and the other is answered with it. A job that looks dead is marked failed only under its own lock,
    /// after reading it again.
    /// </summary>
    /// <exception cref="AmbiguousContentTypeException">Two stored names differ only by case and none is exact.</exception>
    public static async Task<StartResult> StartAsync(
        IDocumentSession session, string? type, Guid startedBy, string model, TimeProvider clock, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, $"ai-reindex-start:{session.TenantId}");

        var now = clock.GetUtcNow();
        var requested = type is null ? null : (await TypeLookup.FindAsync(session, type, ct))?.Name;
        if (type is not null && requested is null)
        {
            return new StartResult(StartOutcome.UnknownType, null);
        }

        var running = (await session.Query<ReindexJob>()
            .Where(j => j.State == ReindexJobState.Queued || j.State == ReindexJobState.Running)
            .ToListAsync(ct)).ToList();
        await MarkDeadAsync(session, running, now, ct);

        if (running.Count > 0)
        {
            var current = running[0];
            return new StartResult(current.Covers(requested) ? StartOutcome.Joined : StartOutcome.Busy, current);
        }

        var types = requested is not null
            ? [requested]
            : (await session.Query<ContentTypeDefinition>().Select(d => d.Name).ToListAsync(ct))
                .OrderBy(n => n, StringComparer.Ordinal).ToList();
        var job = new ReindexJob
        {
            Id = Guid.NewGuid(),
            ContentType = requested,
            Types = types,
            Model = model,
            Total = await CountVisibleAsync(session, types, ct),
            StartedBy = startedBy,
            CreatedAt = now,
            UpdatedAt = now,
        };
        session.Store(job);
        await new ReindexJobCommand { TenantId = session.TenantId, JobId = job.Id }
            .QueueJobAsync(expireOn: now.UtcDateTime.Add(QueueLifetime), ct: ct);
        await session.SaveChangesAsync(ct);
        return new StartResult(StartOutcome.Started, job);
    }

    /// <summary>
    /// Takes the jobs that have not moved for <see cref="StaleAfter"/> out of <paramref name="running"/>, and marks them
    /// failed in the session's save.
    /// </summary>
    private static async Task MarkDeadAsync(IDocumentSession session, List<ReindexJob> running, DateTimeOffset now, CancellationToken ct)
    {
        for (var i = running.Count - 1; i >= 0; i--)
        {
            if (now - running[i].UpdatedAt <= StaleAfter)
            {
                continue;
            }

            // A run may still be writing this job, so wait for its lock and look again before calling it dead.
            await LockJobAsync(session, running[i].Id, ct);
            var current = await session.LoadAsync<ReindexJob>(running[i].Id, ct);
            if (current is null || current.IsFinal())
            {
                running.RemoveAt(i);
            }
            else if (now - current.UpdatedAt <= StaleAfter)
            {
                running[i] = current;
            }
            else
            {
                current.State = ReindexJobState.Failed;
                current.Message = "The job did not move for a long time, so a new one was started.";
                current.FinishedAt = current.UpdatedAt = now;
                session.Store(current);
                running.RemoveAt(i);
            }
        }
    }

    private static async Task<int> CountVisibleAsync(IQuerySession session, List<string> types, CancellationToken ct) =>
        types.Count == 0
            ? 0
            : await session.Query<Content>().CountAsync(
                c => types.Contains(c.ContentType) && c.Status == ContentStatus.Published && c.Sensitivity == SensitivityLevel.Public, ct);

    /// <summary>
    /// Queues another run of a job that has entries left, and clears the count of failed runs in the same save. The
    /// queue counts attempts per run it holds, and this starts a new one, so the count starts again with it.
    /// </summary>
    public static async Task QueueAsync(IDocumentStore store, string tenantId, Guid jobId, CancellationToken ct)
    {
        await using var session = store.LightweightSession(tenantId);
        await LockAsync(session, jobId, ct);
        if (await session.LoadAsync<ReindexJob>(jobId, ct) is { FailedRuns: > 0 } job)
        {
            job.FailedRuns = 0;
            session.Store(job);
        }

        using (JobEnqueue.On(session))
        {
            await new ReindexJobCommand { TenantId = tenantId, JobId = jobId }
                .QueueJobAsync(expireOn: DateTime.UtcNow.Add(QueueLifetime), ct: ct);
        }

        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Runs the job until it ends, or for <paramref name="maxBatches"/> batches, or until <paramref name="budget"/> has
    /// passed. True when entries are left and the job should be queued again.
    /// </summary>
    /// <remarks>
    /// <paramref name="afterBatch"/> is called with the batch count once a batch has committed, and before the next one
    /// starts. What it throws ends the run there, as a crash would.
    /// </remarks>
    public static async Task<bool> RunAsync(
        ReindexContext context, string tenantId, Guid jobId, int? maxBatches, TimeSpan budget, CancellationToken ct,
        Func<int, Task>? afterBatch = null)
    {
        if (!context.Embed.IsConfigured)
        {
            await FinishAsync(context, tenantId, jobId, ReindexJobState.Failed, NotConfiguredMessage, ct);
            return false;
        }

        var started = Stopwatch.StartNew();
        for (var batches = 0; ;)
        {
            if (await BatchAsync(context, tenantId, jobId, ct) == BatchEnd.Finished)
            {
                return false;
            }

            batches++;
            if (afterBatch is not null)
            {
                await afterBatch(batches);
            }

            if (maxBatches is { } limit && batches >= limit || started.Elapsed >= budget)
            {
                return true;
            }
        }
    }

    private static async Task<BatchEnd> BatchAsync(ReindexContext context, string tenantId, Guid jobId, CancellationToken ct)
    {
        Plan plan;
        await using (var read = context.Store.QuerySession(tenantId))
        {
            if (await read.LoadAsync<ReindexJob>(jobId, ct) is not { } job || job.IsFinal())
            {
                return BatchEnd.Finished;
            }

            plan = await PlanAsync(read, job, context.BatchSize, ct);
        }

        if (plan.Definition is null)
        {
            await FinishAsync(context, tenantId, jobId, ReindexJobState.Completed, null, ct);
            return BatchEnd.Finished;
        }

        var made = await EmbedWithinDeadlineAsync(context, plan, ct);
        if (made.Any(m => m.Sent) && made.All(m => m.Vector is null))
        {
            // The backend was asked and answered nothing every time. A batch of entries with no text to send is not that.
            throw new InvalidOperationException(NoVectorsMessage);
        }

        return await WriteAsync(context, tenantId, jobId, plan, made, ct);
    }

    /// <summary>
    /// Embeds the batch, and gives up on it when the deadline passes, so a backend that hangs ends the attempt before the
    /// queue's lease does and the failure is noted on the job. The caller's own cancellation is passed on as it is.
    /// </summary>
    /// <exception cref="TimeoutException">The backend did not finish the batch within the deadline.</exception>
    private static async Task<List<Embedded>> EmbedWithinDeadlineAsync(ReindexContext context, Plan plan, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (context.BatchDeadline is { } limit)
        {
            deadline.CancelAfter(limit);
        }

        try
        {
            return await EmbeddingWriter.EmbedAsync(context.Embed, plan.Definition!, plan.Items, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException(TimedOutMessage);
        }
    }

    /// <summary>
    /// The next batch: the entries after the job's cursor in its current type, or the first batch of the next type that
    /// has any. A definition of null means there are none left.
    /// </summary>
    private static async Task<Plan> PlanAsync(IQuerySession read, ReindexJob job, int batchSize, CancellationToken ct)
    {
        var typeIndex = job.TypeIndex;
        var cursor = job.Cursor;
        for (; typeIndex < job.Types.Count; typeIndex++, cursor = Guid.Empty)
        {
            var type = job.Types[typeIndex];
            var definition = await FindDefinitionAsync(read, type, ct);
            if (definition is null)
            {
                continue;
            }

            var items = await read.Query<Content>()
                .Where(c => c.ContentType == definition.Name
                            && c.Status == ContentStatus.Published
                            && c.Sensitivity == SensitivityLevel.Public
                            && c.Id > cursor)
                .OrderBy(c => c.Id)
                .Take(batchSize)
                .ToListAsync(ct);
            if (items.Count > 0)
            {
                return new Plan(job.TypeIndex, job.Cursor, typeIndex, definition, items.ToList());
            }
        }

        return new Plan(job.TypeIndex, job.Cursor, typeIndex, null, []);
    }

    /// <summary>The definition of a type the job walks. A type removed since the job started, or one two names of which differ only by case, is passed over.</summary>
    private static async Task<ContentTypeDefinition?> FindDefinitionAsync(IQuerySession read, string type, CancellationToken ct)
    {
        try
        {
            return await TypeLookup.FindAsync(read, type, ct);
        }
        catch (AmbiguousContentTypeException)
        {
            return null;
        }
    }

    private static async Task<BatchEnd> WriteAsync(
        ReindexContext context, string tenantId, Guid jobId, Plan plan, List<Embedded> made, CancellationToken ct)
    {
        await using var write = context.Store.LightweightSession(tenantId);
        await LockAsync(write, jobId, ct);
        var job = await write.LoadAsync<ReindexJob>(jobId, ct);
        if (job is null || job.IsFinal() || job.TypeIndex != plan.ReadTypeIndex || job.Cursor != plan.ReadCursor)
        {
            // Another run moved the job since this batch read it. Its batch is the one that counts.
            return BatchEnd.Finished;
        }

        var definition = plan.Definition!;
        var type = definition.Name;
        var ids = made.Select(m => m.Entry.Id).ToArray();
        var live = (await write.LoadManyAsync<Content>(ct, ids))
            .Where(c => c.ContentType == type && c.Status == ContentStatus.Published && c.Sensitivity == SensitivityLevel.Public)
            .Select(c => c.Id).ToHashSet();
        var table = context.Search.WritableSql;
        var written = EmbeddingWriter.Store(write, definition, type, made.Where(m => live.Contains(m.Entry.Id)), table, context.Model);
        EmbeddingWriter.LogDocumentsOnly(context.Logger, written, type, table);

        job.Indexed += written.Indexed;
        job.Skipped += written.Skipped + (made.Count - live.Count);
        job.TypeIndex = plan.NextTypeIndex;
        job.Cursor = plan.Items[^1].Id;
        job.State = ReindexJobState.Running;
        job.Message = null;
        job.UpdatedAt = context.Clock.GetUtcNow();
        write.Store(job);
        await write.SaveChangesAsync(ct);
        return BatchEnd.More;
    }

    /// <summary>
    /// Records that a run of the job failed. Before the queue's last attempt it only says so on the job and the queue
    /// runs it again. On the last it finishes the job as failed, because the queue gives up on the run it holds at the
    /// same count: the count is cleared only when a run queues its successor, not when a batch commits. True when the
    /// job was finished.
    /// </summary>
    public static async Task<bool> NoteFailureAsync(
        ReindexContext context, string tenantId, Guid jobId, string message, int maxAttempts, CancellationToken ct)
    {
        await using var session = context.Store.LightweightSession(tenantId);
        await LockAsync(session, jobId, ct);
        if (await session.LoadAsync<ReindexJob>(jobId, ct) is not { } job || job.IsFinal())
        {
            return false;
        }

        var now = context.Clock.GetUtcNow();
        job.FailedRuns++;
        job.UpdatedAt = now;
        var gaveUp = job.FailedRuns >= maxAttempts;
        job.Message = gaveUp ? $"{message} It failed on each of {job.FailedRuns} tries, so the reindex stopped. Entries already indexed stay." : message;
        if (gaveUp)
        {
            job.State = ReindexJobState.Failed;
            job.FinishedAt = now;
        }

        session.Store(job);
        await session.SaveChangesAsync(ct);
        return gaveUp;
    }

    private static async Task FinishAsync(
        ReindexContext context, string tenantId, Guid jobId, ReindexJobState state, string? message, CancellationToken ct)
    {
        await using var session = context.Store.LightweightSession(tenantId);
        await LockAsync(session, jobId, ct);
        if (await session.LoadAsync<ReindexJob>(jobId, ct) is not { } job || job.IsFinal())
        {
            return;
        }

        job.State = state;
        job.Message = message;
        job.FinishedAt = job.UpdatedAt = context.Clock.GetUtcNow();
        session.Store(job);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>The job's lock, held to the end of the session's transaction. Opens the transaction when there is none.</summary>
    private static async Task LockAsync(IDocumentSession session, Guid jobId, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await LockJobAsync(session, jobId, ct);
    }

    /// <summary>The job's lock in the transaction the session already has.</summary>
    private static Task LockJobAsync(IDocumentSession session, Guid jobId, CancellationToken ct) =>
        session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, $"ai-reindex:{session.TenantId}:{jobId}");
}
