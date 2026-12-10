using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Features.Tenants.Exports;

/// <summary>
/// Runs a tenant export: reads each source a page at a time into closed parts in a work folder, commits
/// the cursor with every part, writes the members and what the modules contribute, and builds the
/// archive last.
/// </summary>
/// <remarks>
/// A run works for a bounded slice and answers true when work is left, so the queue runs it again. A
/// part is a file that only has its final name once it is closed, and the job records the part and the
/// cursor in the same save. A run that stops anywhere, a crash included, finds the job at its last
/// closed part, throws away the part that was open and goes on, so no line is written twice. One run
/// of a job at a time holds an advisory lock. Nothing here reads another tenant's rows: each source reads
/// the partition or the slug it is given, and the job lives in the tenant's own partition.
/// </remarks>
internal sealed class TenantExportRunner(
    IDocumentStore store,
    TenantDocumentWalker walker,
    IServiceProvider services,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<TenantExportRunner> logger)
{
    public const string RequestedAction = "tenant.export.requested";
    public const string CompletedAction = "tenant.export.completed";
    public const string FailedAction = "tenant.export.failed";
    public const string DownloadedAction = "tenant.export.downloaded";
    public const string AuditTarget = "TenantExportJob";

    /// <summary>Tests only: runs after a part is closed and committed, with how many this run has closed. What it throws ends the run there, as a crash would.</summary>
    internal Func<int, Task>? AfterPart { get; set; }

    /// <summary>Tests only: called with the number of parts the job holds, this one included, after a part is renamed to its final name and before the job saves its cursor.</summary>
    internal Func<int, Task>? AfterPartFile { get; set; }

    /// <summary>The advisory lock key of a job's run. Two runs of one job cannot hold it together.</summary>
    internal static long LockKey(Guid jobId) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"barakocms:tenant-export:{jobId:N}")));

    /// <summary>The id of an audit row of a job, so a step that runs twice writes one row.</summary>
    internal static Guid AuditId(Guid jobId, string action) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"barakocms:{action}:{jobId:N}"))[..16]);

    /// <summary>How long one run works before it queues itself again: half the queue's lease.</summary>
    public static TimeSpan SliceBudget(IConfiguration configuration) =>
        TimeSpan.FromSeconds(Math.Max(1, barakoCMS.Infrastructure.Jobs.JobOptions.FromConfiguration(configuration).LeaseSeconds / 2));

    /// <summary>
    /// Runs the job for up to <paramref name="budget"/>. True when work is left and the job should be queued again.
    /// A job that cannot go on and should not be tried again is finished as failed here, and the answer is false.
    /// </summary>
    public async Task<bool> RunAsync(string slug, Guid jobId, TimeSpan budget, CancellationToken ct)
    {
        await using var lease = await AdvisoryLease.AcquireAsync(store, LockKey(jobId), ct);
        if (lease is null)
        {
            return false;
        }

        var job = await LoadAsync(slug, jobId, ct);
        if (job is null || job.IsFinal())
        {
            return false;
        }

        try
        {
            if (lease.PoolerSuspected && AdvisoryLease.RefuseBehindPooler(configuration))
            {
                throw new TenantExportStopException("The database connection cannot hold a lock for the export, so it was stopped.");
            }

            return await RunLockedAsync(slug, job, budget, ct);
        }
        catch (TenantExportStopException stop)
        {
            try
            {
                await FailAsync(slug, job, stop.Message, ct);
            }
            catch (TenantExportCancelledException)
            {
                // Cancelled while it was being stopped: the cancel stands.
                RemoveFiles(slug, job.Id);
            }

            return false;
        }
        catch (TenantExportCancelledException)
        {
            // The part that was being written when the cancel came made its folder again, so the cancel's own cleanup is not enough.
            RemoveFiles(slug, job.Id);
            return false;
        }
    }

    private async Task<bool> RunLockedAsync(string slug, TenantExportJob job, TimeSpan budget, CancellationToken ct)
    {
        var options = TenantExportOptions.From(configuration);
        if (!options.Configured)
        {
            throw new TenantExportStopException(TenantExportMessages.NotConfigured);
        }

        var tenant = await FindTenantAsync(slug, ct);
        if (tenant is null || tenant.Status == TenantStatus.Erased || tenant.Erasure is not null)
        {
            throw new TenantExportStopException(TenantExportMessages.TenantGone);
        }

        var paths = new TenantExportPaths(options.Directory!);
        var work = paths.WorkDirectory(slug, job.Id);
        Directory.CreateDirectory(work);
        if (FreeBytes(work) is { } free && free < options.PartMaxBytes * 2)
        {
            throw new TenantExportStopException(TenantExportMessages.NoDisk);
        }

        job.State = TenantExportState.Running;
        job.Consistent &= tenant.Status != TenantStatus.Active;
        job.BytesWritten = DiskUsage(work);
        await SaveAsync(slug, job, ct);

        var run = new Run(slug, job, options, paths, work, Stopwatch.StartNew(), budget);
        var inventory = walker.Inventory();
        if (!await WriteSourcesAsync(run, inventory, ct) || !await WriteContributorsAsync(run, ct))
        {
            return true;
        }

        await AssembleAsync(run, tenant, inventory, ct);
        return false;
    }

    private async Task<bool> WriteSourcesAsync(Run run, TenantDocumentInventory inventory, CancellationToken ct)
    {
        var closed = 0;
        foreach (var progress in run.Job.Sources.Where(p => p.Written && !p.Finished))
        {
            var source = inventory.Sources.FirstOrDefault(s => s.Name == progress.Name)
                         ?? throw new TenantExportStopException("A source the export started with is no longer known to this host, so it was stopped.");
            if (progress.Projected)
            {
                await WriteMembersAsync(run, progress, ct);
                continue;
            }

            var policy = inventory.ExportPolicyOf(source);
            var dropFields = policy?.DropFields ?? [];
            var redactor = policy?.Redactor;
            if (source.DocumentType == typeof(barakoCMS.Models.Content))
            {
                redactor = await TenantExportContentTokens.BuildAsync(store, run.Slug, ct);
            }

            while (!progress.Finished)
            {
                if (run.Clock.Elapsed >= run.Budget)
                {
                    return false;
                }

                if (await WritePartAsync(run, source, progress, dropFields, redactor, ct) && AfterPart is { } hook)
                {
                    // Only a part that closed counts. A source with no rows closes none.
                    closed++;
                    await hook(closed);
                }
            }
        }

        return true;
    }

    /// <summary>Reads pages until the part is full or the source is out of rows, closes the part and commits it with the cursor.</summary>
    private async Task<bool> WritePartAsync(
        Run run, TenantRowSource source, TenantExportSourceProgress progress, IReadOnlyList<string> dropFields,
        Func<System.Text.Json.Nodes.JsonObject, IReadOnlyCollection<string>>? redactor, CancellationToken ct)
    {
        var number = progress.Parts.Count + 1;
        var entry = $"data/{TenantExportPaths.SourceFolder(progress.Name)}/part-{number:D4}.ndjson";
        using var part = new TenantExportPartFile(run.Paths.PartFile(run.Work, TenantExportPaths.SourceFolder(progress.Name), number), entry);
        var cursor = progress.Cursor;
        var redacted = new Dictionary<string, long>();
        var exhausted = false;

        while (!exhausted && part.Rows < run.Options.PartMaxRows && part.Bytes < run.Options.PartMaxBytes)
        {
            var take = (int)Math.Min(run.Options.BatchSize, run.Options.PartMaxRows - part.Rows);
            var page = await source.ReadRawPageAsync(store, run.Slug, cursor, take, ct);
            foreach (var line in page.Lines)
            {
                part.Write(TenantExportLines.Prepare(line, dropFields, redacted, redactor));
            }

            exhausted = page.Lines.Count < take;
            cursor = page.LastKey ?? cursor;
            if (run.Job.BytesWritten + part.Bytes > run.Options.MaxBytes)
            {
                throw new TenantExportStopException(TenantExportMessages.OverCap);
            }
        }

        if (part.Rows == 0)
        {
            progress.Finished = true;
            await SaveAsync(run.Slug, run.Job, ct);
            return false;
        }

        var closed = part.Close();
        progress.Parts.Add(closed);
        progress.Done += closed.Rows;
        progress.Cursor = cursor;
        progress.Finished = exhausted;
        foreach (var (field, rows) in redacted)
        {
            progress.Redacted[field] = progress.Redacted.GetValueOrDefault(field) + rows;
        }

        run.Job.BytesWritten += closed.Bytes;
        if (AfterPartFile is { } between)
        {
            await between(run.Job.Sources.Sum(p => p.Parts.Count));
        }

        await SaveAsync(run.Slug, run.Job, ct);
        return true;
    }

    /// <summary>
    /// The members: every membership of the tenant joined to its person, one line each. Written whole and again
    /// from the start on a retry, because it is a small file and has no cursor. Never the user row.
    /// </summary>
    private async Task WriteMembersAsync(Run run, TenantExportSourceProgress progress, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        using var part = new TenantExportPartFile(
            Path.Combine(run.Work, TenantExportPaths.MembersEntry), TenantExportPaths.MembersEntry);
        Guid? after = null;
        while (true)
        {
            IQueryable<Membership> rows = query.Query<Membership>().Where(m => m.TenantSlug == run.Slug);
            if (after is { } last)
            {
                rows = rows.Where(m => m.Id > last);
            }

            var page = await rows.OrderBy(m => m.Id).Take(run.Options.BatchSize).ToListAsync(ct);
            if (page.Count == 0)
            {
                break;
            }

            var userIds = page.Select(m => m.UserId).Distinct().ToArray();
            var roleIds = page.SelectMany(m => m.RoleIds).Distinct().ToArray();
            var users = (await query.Query<User>().Where(u => userIds.Contains(u.Id)).ToListAsync(ct)).ToDictionary(u => u.Id);
            var roles = (await query.Query<Role>().Where(r => roleIds.Contains(r.Id)).ToListAsync(ct)).ToDictionary(r => r.Id, r => r.Name);
            foreach (var member in page)
            {
                users.TryGetValue(member.UserId, out var person);
                part.Write(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    userId = member.UserId,
                    email = person?.Email,
                    displayName = person?.DisplayName,
                    roles = member.RoleIds.Select(id => roles.GetValueOrDefault(id)).Where(n => n is not null).Order(StringComparer.Ordinal).ToArray(),
                    status = member.Status.ToString(),
                    joinedAt = member.JoinedAt,
                    profile = member.Profile,
                }));
            }

            after = page[^1].Id;
        }

        var closed = part.Close();
        progress.Parts = [closed];
        progress.Done = closed.Rows;
        progress.Finished = true;
        run.Job.BytesWritten = DiskUsage(run.Work);
        await SaveAsync(run.Slug, run.Job, ct);
    }

    private async Task<bool> WriteContributorsAsync(Run run, CancellationToken ct)
    {
        using var scope = services.CreateScopeForTenant(run.Slug);
        var writer = new WorkWriter(run);
        foreach (var contributor in scope.ServiceProvider.GetServices<ITenantExportContributor>().OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            if (run.Job.FinishedContributors.Contains(contributor.Name))
            {
                continue;
            }

            var done = await contributor.WriteAsync(writer, run.Slug, ct);
            if (!done)
            {
                if (!writer.ShouldPause)
                {
                    throw new TenantExportStopException("A module stopped writing its part of the export, so it was stopped.");
                }

                await SaveAsync(run.Slug, run.Job, ct);
                return false;
            }

            run.Job.FinishedContributors.Add(contributor.Name);
            await SaveAsync(run.Slug, run.Job, ct);
        }

        return true;
    }

    /// <summary>Builds the archive, records it on the job, and takes the work folder away.</summary>
    private async Task AssembleAsync(Run run, Tenant tenant, TenantDocumentInventory inventory, CancellationToken ct)
    {
        var temp = run.Paths.TempArchive(run.Slug, run.Job.Id);
        var final = run.Paths.Archive(run.Slug, run.Job.Id);
        var now = clock.GetUtcNow();
        try
        {
            await TenantExportArchive.BuildAsync(run.Work, temp, run.Job, tenant, inventory, now, ct);
            var hash = await TenantExportArchive.HashFileAsync(temp, ct);
            File.Move(temp, final, overwrite: true);

            run.Job.ArchiveSha256 = hash;
            run.Job.ArchiveBytes = new FileInfo(final).Length;
            run.Job.FinishedAt = now;
            run.Job.ExpiresAt = now.Add(run.Options.Retention);
            run.Job.Message = null;
            await RecordAsync(run.Slug, run.Job, CompletedAction, Metadata(run.Job), ct);
            run.Job.State = TenantExportState.Completed;
            await SaveAsync(run.Slug, run.Job, ct);
        }
        finally
        {
            TryDelete(temp);
        }

        TryDeleteDirectory(run.Work);
    }

    /// <summary>Marks the job failed with a fixed message, removes what it wrote, and records the failure once.</summary>
    /// <summary>Removes the work folder, the temporary archive and the archive of a job, for a job that failed or was cancelled.</summary>
    private void RemoveFiles(string slug, Guid jobId)
    {
        var options = TenantExportOptions.From(configuration);
        if (!options.Configured)
        {
            return;
        }

        var paths = new TenantExportPaths(options.Directory!);
        TryDelete(paths.TempArchive(slug, jobId));
        TryDelete(paths.Archive(slug, jobId));
        TryDeleteDirectory(paths.WorkDirectory(slug, jobId));
    }

    public async Task FailAsync(string slug, TenantExportJob job, string message, CancellationToken ct)
    {
        job.State = TenantExportState.Failed;
        job.Message = message;
        job.FinishedAt = clock.GetUtcNow();
        job.ExpiresAt = null;
        RemoveFiles(slug, job.Id);

        await RecordAsync(slug, job, FailedAction, new Dictionary<string, object> { ["jobId"] = job.Id, ["message"] = message }, ct);
        await SaveAsync(slug, job, ct);
        logger.LogWarning("Tenant export {JobId} of {Tenant} was stopped: {Message}", job.Id, slug, message);
    }

    /// <summary>
    /// Records that a run failed. Before the queue's last attempt it says so on the job and the queue runs it
    /// again. On the last it finishes the job as failed, because the queue gives up at the same count.
    /// </summary>
    /// <remarks>
    /// The count matches the queue's count for the record that is failing. A queued run stays one record, retried in
    /// place, until it queues its successor, so the count goes back to zero there
    /// (<see cref="TenantExportService.QueueAsync"/>) and not when a part closes: a run that closes a part and then
    /// fails is still the same record, and the queue counts that failure against it.
    /// </remarks>
    public async Task<bool> NoteFailureAsync(string slug, Guid jobId, int maxAttempts, CancellationToken ct)
    {
        var job = await LoadAsync(slug, jobId, ct);
        if (job is null || job.IsFinal())
        {
            return false;
        }

        job.FailedRuns++;
        if (job.FailedRuns >= maxAttempts)
        {
            await FailAsync(slug, job, TenantExportMessages.Failed, ct);
            return true;
        }

        job.Message = TenantExportMessages.Retrying;
        await SaveAsync(slug, job, ct);
        return false;
    }

    internal static Dictionary<string, object> Metadata(TenantExportJob job) => new()
    {
        ["jobId"] = job.Id,
        ["bytes"] = job.ArchiveBytes ?? job.BytesWritten,
        ["archiveSha256"] = job.ArchiveSha256 ?? string.Empty,
        ["consistent"] = job.Consistent,
        ["includeAudit"] = job.IncludeAudit,
        ["sources"] = job.Sources.Where(s => s.Written).ToDictionary(s => s.Name, s => s.Done),
        ["notExported"] = job.Sources.Where(s => !s.Written).ToDictionary(s => s.Name, s => s.Total),
    };

    /// <summary>Writes an audit row of the job in the exported tenant's audit, once for the job and the action.</summary>
    internal async Task RecordAsync(string slug, TenantExportJob job, string action, Dictionary<string, object> metadata, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        if (await AuditLog.RecordOnceAsync(session, AuditId(job.Id, action), slug, action, job.RequestedBy, job.RequestedByName,
                AuditTarget, job.Id.ToString(), metadata, null, ct))
        {
            await session.SaveChangesAsync(ct);
        }
    }

    private async Task<TenantExportJob?> LoadAsync(string slug, Guid jobId, CancellationToken ct)
    {
        await using var session = store.QuerySession(TenantScopes.TenantIdFor(slug));
        return await session.LoadAsync<TenantExportJob>(jobId, ct);
    }

    /// <summary>Tests only: runs between the save's read of the stored job and its write, so a test can cancel in that window.</summary>
    internal Func<Task>? BeforeSaveWrite { get; set; }

    /// <summary>Tests only: runs between the save's read of the stored version and its read of the stored job, so a test can cancel in that window.</summary>
    internal Func<Task>? BetweenSaveReads { get; set; }

    /// <summary>
    /// The version of the stored job, read on its own and null when there is none. A write that names it is refused
    /// when the job was written after this read, so it is read before the job, never after.
    /// </summary>
    internal static async Task<Guid?> StoredVersionAsync(IQuerySession session, Guid jobId, CancellationToken ct) =>
        (await session.MetadataForAsync(new TenantExportJob { Id = jobId }, ct))?.CurrentVersion;

    private async Task SaveAsync(string slug, TenantExportJob job, CancellationToken ct)
    {
        job.UpdatedAt = clock.GetUtcNow();
        for (var attempt = 0; ; attempt++)
        {
            await using var session = store.LightweightSession(TenantScopes.TenantIdFor(slug));

            // An operator can cancel a running export. What the cancel set is not written over, and the run ends. The
            // version is read first and the job second, so a cancel after the version read makes the version stale and
            // the write below is refused, and one before it is seen in the job.
            var version = await StoredVersionAsync(session, job.Id, ct);
            if (BetweenSaveReads is { } between)
            {
                await between();
            }

            var stored = await session.LoadAsync<TenantExportJob>(job.Id, ct);
            if (version is null || stored is null or { State: TenantExportState.Expired })
            {
                throw new TenantExportCancelledException();
            }

            session.UpdateExpectedVersion(job, version.Value);
            if (BeforeSaveWrite is { } hook)
            {
                await hook();
            }

            try
            {
                await session.SaveChangesAsync(ct);
                return;
            }
            catch (Exception e) when (ConcurrencyConflict.Is(e))
            {
                // Somebody wrote the job after it was read. A cancel ends the run. Any other write is read again once.
                await using var query = store.QuerySession(TenantScopes.TenantIdFor(slug));
                if (await query.LoadAsync<TenantExportJob>(job.Id, ct) is null or { State: TenantExportState.Expired })
                {
                    throw new TenantExportCancelledException();
                }

                if (attempt > 0)
                {
                    throw;
                }
            }
        }
    }

    private async Task<Tenant?> FindTenantAsync(string slug, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        return await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct);
    }

    /// <summary>Free bytes on the volume of the path, or null when the platform cannot say.</summary>
    internal static long? FreeBytes(string path)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long DiskUsage(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(".open", StringComparison.Ordinal))
                .Sum(f => new FileInfo(f).Length)
            : 0;

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the sweep.
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the sweep.
        }
    }

    /// <summary>One run's state.</summary>
    private sealed record Run(
        string Slug, TenantExportJob Job, TenantExportOptions Options, TenantExportPaths Paths, string Work, Stopwatch Clock, TimeSpan Budget);

    /// <summary>Where a contributor puts its entries: files in the work folder, written whole or not at all.</summary>
    private sealed class WorkWriter(Run run) : ITenantExportWriter
    {
        public bool ShouldPause => run.Clock.Elapsed >= run.Budget;

        public bool Has(string entryName) =>
            run.Paths.EntryFile(run.Work, entryName) is { } path && File.Exists(path);

        public async Task WriteAsync(string entryName, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken)
        {
            var final = run.Paths.EntryFile(run.Work, entryName)
                        ?? throw new ArgumentException($"'{entryName}' is not an entry name a module may write.", nameof(entryName));
            var temp = Path.Combine(run.Work, "tmp", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            try
            {
                await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await write(stream, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }

                var size = new FileInfo(temp).Length;
                if (run.Job.BytesWritten + size > run.Options.MaxBytes)
                {
                    throw new TenantExportStopException(TenantExportMessages.OverCap);
                }

                File.Move(temp, final, overwrite: true);
                run.Job.BytesWritten += size;
            }
            finally
            {
                TryDelete(temp);
            }
        }

        public void NoteMissing(string entryName)
        {
            // Noted again when a paused run goes back over the same file, which is not a second missing file.
            var name = entryName.Length > 200 ? entryName[..200] : entryName;
            if (run.Job.Missing.Contains(name))
            {
                return;
            }

            run.Job.MissingCount++;
            if (run.Job.Missing.Count < 1000)
            {
                run.Job.Missing.Add(name);
            }
        }
    }
}
