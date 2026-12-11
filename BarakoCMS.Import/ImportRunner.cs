using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Envelope;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Talaan;

namespace BarakoCMS.Import;

/// <summary>
/// Runs a background import: the starter's rights are read again before every batch, each batch
/// writes its rows and moves the job's cursor in one transaction, and a job that stopped anywhere
/// goes on from its cursor.
/// </summary>
/// <remarks>
/// Rows go through the same writer as the inline import and the JSON bulk create, so validation,
/// lifecycle hooks, the per row create check and the events are the ones they have. A batch defers
/// its events and after commit work to its own commit, so what listens to content changes, workflows
/// among it, sees a batch's rows when that batch commits and not when the whole import ends.
///
/// Each entry has an id derived from the job and its sheet row. The cursor and the rows commit
/// together, so a batch is never half done, and an entry found under its id is counted and not
/// written again, which covers a cursor that is behind the rows. A batch holds a lock on the job
/// until it commits and checks the cursor under it, so two nodes running one job cannot both write a
/// batch.
/// </remarks>
internal static class ImportRunner
{
    /// <summary>How long a queued run waits to be picked up before it is dropped, as long as a kept sheet lives.</summary>
    public static readonly TimeSpan QueueLifetime = SheetKeeper.Lifetime;

    internal const string RetryMessage = "A batch failed. The import will be tried again from where it stopped.";
    internal const string TimeoutMessage = "A batch ran past its time limit. The import will be tried again from where it stopped.";
    internal const string GoneMessage = "The kept sheet is gone, so the import could not go on.";

    private enum BatchEnd
    {
        More,
        Finished,
    }

    /// <summary>The sheet as parsed once for a run, with its width, which costs a pass to ask for.</summary>
    private sealed record ParsedSheet(SheetData Data, int Columns);

    /// <summary>How long one run works before it queues itself again: half the queue's lease.</summary>
    public static TimeSpan SliceBudget(IConfiguration configuration) =>
        TimeSpan.FromSeconds(Math.Max(1, JobOptions.FromConfiguration(configuration).LeaseSeconds / 2));

    /// <summary>The id of the entry a sheet row makes, the same on every run of the job.</summary>
    public static Guid EntryId(Guid jobId, int row) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"import-job:{jobId:N}:{row}"))[..16]);

    /// <summary>
    /// Starts the job in <paramref name="session"/>: takes the sheet, stores the job and queues its
    /// run, all committed by the one save, or none of it. False when another request took the sheet.
    /// </summary>
    public static async Task<bool> StartAsync(IDocumentSession session, ImportJob job, CancellationToken ct)
    {
        if (!await SheetKeeper.AttachAsync(session, job.SheetId, job.Id, ct))
            return false;

        session.Store(job);
        await new ImportJobCommand { TenantId = session.TenantId, JobId = job.Id }
            .QueueJobAsync(expireOn: DateTime.UtcNow.Add(QueueLifetime), ct: ct);
        await session.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Queues another run of a job that has rows left, and clears the count of failed runs in the same save. The
    /// queue counts attempts per run it holds, and this starts a new one, so the count starts again with it.
    /// </summary>
    public static async Task QueueAsync(IDocumentStore store, string tenantId, Guid jobId, TimeSpan? delay, CancellationToken ct)
    {
        await using var session = store.LightweightSession(tenantId);
        await LockAsync(session, jobId, ct);
        if (await session.LoadAsync<ImportJob>(jobId, ct) is { FailedRuns: > 0 } job)
        {
            job.FailedRuns = 0;
            session.Store(job);
        }

        using (JobEnqueue.On(session))
        {
            await new ImportJobCommand { TenantId = tenantId, JobId = jobId }.QueueJobAsync(
                delay is { } wait ? DateTime.UtcNow.Add(wait) : null, DateTime.UtcNow.Add(QueueLifetime), ct);
        }

        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Runs the job until it ends, or for <paramref name="maxBatches"/> batches, or until
    /// <paramref name="budget"/> has passed. True when rows are left and the job should be queued again.
    /// </summary>
    /// <remarks>
    /// <paramref name="afterBatch"/> is called with the batch count once a batch has committed, and
    /// before the next one starts. What it throws ends the run there, as a crash would.
    /// </remarks>
    public static async Task<bool> RunAsync(
        IServiceScopeFactory scopes, IDocumentStore store, IConfiguration configuration, string tenantId, Guid jobId,
        int? maxBatches, TimeSpan budget, CancellationToken ct, Func<int, Task>? afterBatch = null)
    {
        var started = Stopwatch.StartNew();
        await using var read = store.QuerySession(tenantId);
        var job = await read.LoadAsync<ImportJob>(jobId, ct);
        if (job is null || job.IsFinal())
            return false;

        var sheet = await ReadSheetAsync(scopes, store, configuration, tenantId, job, ct);
        if (sheet is null)
            return false;

        for (var batches = 0; ;)
        {
            if (await BatchAsync(scopes, configuration, tenantId, jobId, sheet, ct) == BatchEnd.Finished)
                return false;

            batches++;
            if (afterBatch is not null)
                await afterBatch(batches);

            if (maxBatches is { } limit && batches >= limit || started.Elapsed >= budget)
                return true;
        }
    }

    /// <summary>
    /// Records that a run of the job failed. Before the queue's last attempt it only says so on the
    /// job and the queue runs it again. On the last it finishes the job as failed, with its sheet,
    /// because the queue gives up on the run at the same count and nothing would finish the job
    /// before the sweep. True when the job was finished.
    /// </summary>
    /// <remarks>
    /// The count is the job's own and matches the queue's count for the record that is failing. A
    /// queued run stays one record, retried in place, until it queues its successor, so the count goes
    /// back to zero there (<see cref="QueueAsync"/>) and not when a batch commits: a run that commits a
    /// batch and then fails is still the same record, and the queue counts that failure against it.
    /// </remarks>
    public static async Task<bool> NoteFailureAsync(
        IDocumentStore store, string tenantId, Guid jobId, bool timedOut, int maxAttempts, CancellationToken ct)
    {
        await using var session = store.LightweightSession(tenantId);
        await LockAsync(session, jobId, ct);
        if (await session.LoadAsync<ImportJob>(jobId, ct) is not { } job || job.IsFinal())
            return false;

        var failedRuns = job.FailedRuns + 1;
        if (failedRuns >= maxAttempts)
        {
            await FinishAsync(session, jobId, ImportJobState.Failed, GaveUpMessage(timedOut, failedRuns), DateTimeOffset.UtcNow, ct);
            return true;
        }

        job.FailedRuns = failedRuns;
        job.Message = timedOut ? TimeoutMessage : RetryMessage;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        session.Store(job);
        await session.SaveChangesAsync(ct);
        return false;
    }

    private static string GaveUpMessage(bool timedOut, int attempts) =>
        (timedOut ? "A batch ran past its time limit" : "A batch failed")
      + $" on each of {attempts} tries, so the import stopped. Rows already written stay.";

    private static async Task<ParsedSheet?> ReadSheetAsync(
        IServiceScopeFactory scopes, IDocumentStore store, IConfiguration configuration, string tenantId, ImportJob job,
        CancellationToken ct)
    {
        await using var read = store.QuerySession(tenantId);
        var kept = await read.LoadAsync<StoredSheet>(job.SheetId, ct);

        string? refusal = null;
        SheetData? data = null;
        if (kept is null)
            refusal = GoneMessage;
        else if (kept.Content.Length > ImportLimits.MaxUploadBytes(configuration))
            refusal = $"The sheet is over the {ImportLimits.MaxUploadBytes(configuration) / 1024 / 1024} MB this instance will import now.";
        else
        {
            data = await SpreadsheetUpload.ReadKeptAsync(
                kept.Content, kept.FileName, configuration,
                buffer => SpreadsheetGuard.Check(
                    buffer, SpreadsheetLimits.MaxColumns(configuration),
                    SheetRows.RowIndexLimit(configuration, job.HeaderRow, kept: true),
                    SheetRows.RowSetting(configuration, kept: true)),
                message =>
                {
                    refusal = message;
                    return Task.CompletedTask;
                });
        }

        if (data is not null)
            return new ParsedSheet(data, data.ColumnCount);

        using var scope = ScopeFor(scopes, tenantId);
        await FinishAsync(
            scope.ServiceProvider.GetRequiredService<IDocumentSession>(), job.Id, ImportJobState.Failed,
            refusal ?? "The sheet could not be read.", scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow(), ct);
        return null;
    }

    private static async Task<BatchEnd> BatchAsync(
        IServiceScopeFactory scopes, IConfiguration configuration, string tenantId, Guid jobId, ParsedSheet sheet,
        CancellationToken ct)
    {
        using var scope = ScopeFor(scopes, tenantId);
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<IDocumentSession>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

        var job = await db.LoadAsync<ImportJob>(jobId, ct);
        if (job is null || job.IsFinal())
            return BatchEnd.Finished;

        // The request that started the job carried the branch in its envelope. The worker has no
        // request, so the job holds it and every write of the batch runs inside it.
        using var branch = services.GetRequiredService<IEventEnvelopeContext>().Use(job.BranchId, job.BranchCode);

        // The resolver under the cache: the cache is invalidated in the process that made an edit,
        // so a node running this job could go on granting what another node revoked for minutes.
        var permissions = services.GetRequiredService<PermissionResolver>();
        if (await StoppingAsync(db, services, permissions, job, now, ct) is not { } rights)
            return BatchEnd.Finished;

        var mapping = SheetRows.ReadMapping(job.Mapping, rights.Definition, sheet.Columns, out var problem);
        if (mapping is null)
        {
            await FinishAsync(db, jobId, ImportJobState.Failed, $"The mapping no longer fits the sheet. {problem}", now, ct);
            return BatchEnd.Finished;
        }

        var rows = await NextRowsAsync(db, sheet.Data, job, mapping, ct);
        if (rows.Numbers.Count == 0 && rows.AlreadyWritten == 0)
        {
            await FinishAsync(db, jobId, ImportJobState.Completed, null, now, ct);
            return BatchEnd.Finished;
        }

        var batch = new Batch(job, rows, ImportLimits.MaxReportedErrors(configuration), now, sheet.Data.RowCount);
        var result = await RecordBatchWriter.WriteAsync(
            services.GetRequiredService<IContentBatchRunner>(), permissions, rights.User, rights.Definition,
            rights.Definition.Name, job.Status, rows.Records, rows.Numbers, continueOnError: true, dryRun: false,
            TimeSpan.FromSeconds(ImportLimits.MaxSeconds(configuration)), rights.Request, ct,
            batch.ClaimAsync, rows.Ids, batch.SettleAsync, isolateRowFaults: true);

        return result.Claimed && batch.Finished ? BatchEnd.Finished : BatchEnd.More;
    }

    /// <summary>What a batch writes as: the starter, the type, and the request the writer asks field rules of.</summary>
    private sealed record Rights(User User, ContentTypeDefinition Definition, HttpContext Request);

    /// <summary>
    /// The starter, the type and the request to write under when the starter may still run the
    /// import. Otherwise the job is finished as stopped or failed and this answers null.
    /// </summary>
    /// <remarks>
    /// Everything is read from the database for this batch: the user, the roles, the tenant and the
    /// branch. Nothing here comes from a cache or from the request that started the job.
    /// </remarks>
    private static async Task<Rights?> StoppingAsync(
        IDocumentSession db, IServiceProvider services, PermissionResolver permissions, ImportJob job,
        DateTimeOffset now, CancellationToken ct)
    {
        var slug = TenantScopes.SlugFor(db.TenantId);
        var user = await db.LoadAsync<User>(job.OwnerUserId, ct);
        if (await StopReasonAsync(db, user, slug, job, ct) is { } reason)
        {
            await FinishAsync(db, job.Id, ImportJobState.Stopped, reason, now, ct);
            return null;
        }

        var lowered = job.ContentType.ToLower();
        var definition = await db.Query<ContentTypeDefinition>().FirstOrDefaultAsync(d => d.Name.ToLower() == lowered, ct);
        if (definition is null)
        {
            await FinishAsync(db, job.Id, ImportJobState.Failed, "The content type was removed. Rows already written stay.", now, ct);
            return null;
        }

        if (!await permissions.CanPerformActionAsync(user!, definition.Name, "create", null, ct))
        {
            await FinishAsync(
                db, job.Id, ImportJobState.Stopped,
                $"The user who started this import no longer has permission to create {definition.Name} entries. Rows already written stay.",
                now, ct);
            return null;
        }

        var request = await HttpForAsync(user!, slug, db, services, ct);
        if (job.BranchId is { } branch && !(await services.GetRequiredService<IBranchMembership>().BranchesOfAsync(request.User, ct)).Contains(branch))
        {
            await FinishAsync(db, job.Id, ImportJobState.Stopped, "The user who started this import no longer belongs to its branch. Rows already written stay.", now, ct);
            return null;
        }

        return new Rights(user!, definition, request);
    }

    /// <summary>Why the starter or the tenant no longer lets the job write, or null when nothing does.</summary>
    private static async Task<string?> StopReasonAsync(
        IDocumentSession db, User? user, string slug, ImportJob job, CancellationToken ct)
    {
        if (user is null || user.BlockedAt is not null)
            return "The user who started this import can no longer run it. Rows already written stay.";

        // The token epoch is what ends a user's sessions: a password change or reset, an MFA change
        // or a reuse of a refresh token sets it. A job that began before it was set is the old session's.
        if (user.TokensValidFrom is { } validFrom
            && new DateTimeOffset(DateTime.SpecifyKind(validFrom, DateTimeKind.Utc)) > job.CreatedAt)
            return "The sessions of the user who started this import were ended after it began, so it stopped. Rows already written stay.";

        if (slug != Tenant.DefaultSlug
            && await db.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct) is { } tenant
            && tenant.Status != TenantStatus.Active)
            return "This tenant is not active, so the import stopped. Rows already written stay.";

        return null;
    }

    /// <summary>The records of the next batch, with the entries of earlier runs left out.</summary>
    private sealed record NextRows(
        List<Dictionary<string, object>> Records, List<int> Numbers, List<Guid> Ids, int Next, int AlreadyWritten);

    private static async Task<NextRows> NextRowsAsync(
        IDocumentSession db, SheetData sheet, ImportJob job, Dictionary<string, int> mapping, CancellationToken ct)
    {
        var records = new List<Dictionary<string, object>>();
        var numbers = new List<int>();
        var ids = new List<Guid>();
        var row = job.NextRow;
        for (; row < sheet.RowCount && ids.Count < ImportLimits.BackgroundBatchRows; row++)
        {
            if (SheetRows.IsBlank(sheet, row, mapping))
                continue;

            records.Add(SheetRows.ReadRow(sheet, row, mapping));
            numbers.Add(row);
            ids.Add(EntryId(job.Id, row));
        }

        var present = ids.Count == 0
            ? []
            : (await db.Query<Content>().Where(c => ids.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct)).ToHashSet();
        if (present.Count == 0)
            return new NextRows(records, numbers, ids, row, 0);

        var keep = Enumerable.Range(0, ids.Count).Where(i => !present.Contains(ids[i])).ToList();
        return new NextRows(
            keep.Select(i => records[i]).ToList(), keep.Select(i => numbers[i]).ToList(), keep.Select(i => ids[i]).ToList(),
            row, present.Count);
    }

    /// <summary>One batch's hooks into the writer's transaction: take the job, then record what the batch did.</summary>
    private sealed class Batch(ImportJob read, NextRows rows, int maxErrors, DateTimeOffset now, int sheetRows)
    {
        private ImportJob? _locked;

        public bool Finished { get; private set; }

        /// <summary>
        /// Takes the job's lock and reads it again. A batch goes on only when the job is still
        /// running and no other run moved its cursor since this batch read it.
        /// </summary>
        public async Task<bool> ClaimAsync(IDocumentSession session, CancellationToken ct)
        {
            await LockAsync(session, read.Id, ct);
            var fresh = await session.LoadAsync<ImportJob>(read.Id, ct);
            if (fresh is null || fresh.IsFinal() || fresh.NextRow != read.NextRow)
                return false;

            _locked = fresh;
            return true;
        }

        public Task SettleAsync(IDocumentSession session, BatchResult result, CancellationToken ct)
        {
            var job = _locked!;
            job.NextRow = rows.Next;
            job.Created += result.Created + rows.AlreadyWritten;
            job.Failed += result.Errors.Count;
            job.Errors.AddRange(result.Errors.Take(Math.Max(maxErrors - job.Errors.Count, 0)));
            job.State = ImportJobState.Running;
            job.Message = null;
            job.UpdatedAt = now;

            if (rows.Next >= sheetRows)
            {
                job.State = ImportJobState.Completed;
                job.FinishedAt = now;
                session.Delete<StoredSheet>(job.SheetId);
                Finished = true;
            }

            session.Store(job);
            return Task.CompletedTask;
        }
    }

    /// <summary>Finishes the job in the session's own transaction, and deletes its sheet with it.</summary>
    private static async Task FinishAsync(
        IDocumentSession session, Guid jobId, ImportJobState state, string? message, DateTimeOffset now, CancellationToken ct)
    {
        await LockAsync(session, jobId, ct);
        if (await session.LoadAsync<ImportJob>(jobId, ct) is not { } job || job.IsFinal())
            return;

        job.State = state;
        job.Message = message;
        job.FinishedAt = job.UpdatedAt = now;
        session.Store(job);
        session.Delete<StoredSheet>(job.SheetId);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>The job's lock, held to the end of the session's transaction. Opens the transaction when there is none.</summary>
    internal static async Task LockAsync(IDocumentSession session, Guid jobId, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, $"import-job:{session.TenantId}:{jobId}");
    }

    private static IServiceScope ScopeFor(IServiceScopeFactory scopes, string tenantId)
    {
        var scope = scopes.CreateScope();
        try
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Slug = TenantScopes.SlugFor(tenantId);
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The request the writer asks field rules of: the starter as a token would name them, with the
    /// roles they hold in this tenant now, since a file field and the legacy role fallback read the
    /// principal's claims as well as the stored roles.
    /// </summary>
    private static async Task<HttpContext> HttpForAsync(
        User user, string slug, IDocumentSession db, IServiceProvider services, CancellationToken ct)
    {
        var roleIds = await MembershipRoles.EffectiveRoleIdsAsync(db, user, slug, ct);
        var names = roleIds.Count == 0
            ? []
            : (await db.Query<Role>().Where(r => roleIds.Contains(r.Id)).ToListAsync(ct)).Select(r => r.Name).ToList();

        var claims = new List<Claim>
        {
            new(barakoCMS.Modules.ReadOnlyKeyRoutes.UserIdClaim, user.Id.ToString()),
            new("Username", user.Username),
            new("tenant", slug),
        };
        claims.AddRange((names.Count == 0 ? ["User"] : names).Select(name => new Claim(ClaimTypes.Role, name)));

        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, nameof(ImportRunner), "Username", ClaimTypes.Role)),
            RequestServices = services,
        };
    }
}
