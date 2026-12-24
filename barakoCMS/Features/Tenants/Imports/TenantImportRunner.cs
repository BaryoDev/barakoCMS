using System.Diagnostics;
using System.IO.Compression;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// Runs a tenant import: checks the file and the handle, reads every part once to compare it with the manifest, writes the
/// rows in chunks that each commit with the cursor, and makes the handle live with the requester as its administrator.
/// </summary>
/// <remarks>
/// <para>
/// A run works for a bounded slice and answers true when work is left, so the queue runs it again. It always does one unit
/// of work when work is left (a verified part or a committed chunk), so a slow archive read cannot starve the job. A run
/// that stops anywhere, a crash included, finds the job at its last committed chunk, and a chunk is never read again once
/// it is closed. One run of a job at a time holds an advisory lock, and the run holds the handle's erase lock for as long
/// as it works, so an erase and a tenant write cannot run beside it.
/// </para>
/// <para>
/// Every read and write of the job is optimistic: a session remembers the version of the job it loaded, and a save that
/// finds the job written since is refused. A cancel is such a write, so the run ends without writing over it. Nothing
/// that leaves a run carries text from an exception or from the archive: a failure is a fixed sentence, because the queue
/// stores what a handler throws and logs it. Nothing here reads another handle's rows: the job lives in the handle's own
/// partition and every session names it. The row writer sits behind <see cref="ITenantImportWriter"/>.
/// </para>
/// </remarks>
internal sealed partial class TenantImportRunner(
    IDocumentStore store,
    TenantDocumentWalker walker,
    IConfiguration configuration,
    TimeProvider clock,
    ITenantImportWriter writer,
    ITenantDomainSource domains,
    TenantImportFileHost fileHost,
    ILogger<TenantImportRunner> logger)
{
    public const string CompletedAction = "tenant.import.completed";
    public const string FailedAction = "tenant.import.failed";
    public const string RequestedAction = "tenant.import.requested";
    public const string CancelledAction = "tenant.import.cancelled";
    public const string AuditTarget = "TenantImport";

    /// <summary>Tests only: runs after a chunk is committed, with how many chunks this run has committed (a verified part is not one). What it throws ends the run there, as a crash would.</summary>
    internal Func<int, Task>? AfterChunk { get; set; }

    /// <summary>Tests only: runs after a chunk is staged and the job is stored, and before the save, so a test can write the job in that window.</summary>
    internal Func<Task>? BeforeChunkSave { get; set; }

    /// <summary>Tests only: runs when a chunk of a part starts reading, with the rows it had to skip to reach the cursor. A part read once per run skips nothing after its first chunk.</summary>
    internal Action<long>? AfterPartOpen { get; set; }

    /// <summary>Tests only: runs in each attempt of the activation before the job is read, so a test can write the job or the tenant there.</summary>
    internal Func<Task>? BeforeActivate { get; set; }

    /// <summary>Tests only: runs after the activation is staged and before it is saved, so a test can write the job in that window.</summary>
    internal Func<Task>? BeforeActivateSave { get; set; }

    /// <summary>The advisory lock key of a job's run. Two runs of one job cannot hold it together.</summary>
    internal static long LockKey(Guid jobId) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"barakocms:tenant-import:{jobId:N}")));

    /// <summary>The id of an audit row of a job, so a step that runs twice writes one row.</summary>
    internal static Guid AuditId(Guid jobId, string action) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"barakocms:{action}:{jobId:N}"))[..16]);

    /// <summary>How long one run works before it queues itself again: half the queue's lease.</summary>
    public static TimeSpan SliceBudget(IConfiguration configuration) => TenantExportRunner.SliceBudget(configuration);

    /// <summary>
    /// Runs the job for up to <paramref name="budget"/>. True when work is left and the job should be queued again. A job
    /// that cannot go on and should not be tried again is finished as failed here, and the answer is false. A failure that
    /// may pass is thrown as <see cref="TenantImportRetryException"/> and nothing else.
    /// </summary>
    public async Task<bool> RunAsync(string slug, Guid jobId, TimeSpan budget, CancellationToken ct)
    {
        // Started before anything is read, so the archive read counts against the slice.
        var clockRun = Stopwatch.StartNew();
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
                throw new TenantImportStopException(TenantImportMessages.NoLock);
            }

            using var run = new Run(slug, job, budget, clockRun);
            return await RunLockedAsync(run, ct);
        }
        catch (TenantImportStopException stop)
        {
            await FailAsync(slug, jobId, stop.Message, ct);
            return false;
        }
        catch (TenantImportCancelledException)
        {
            return false;
        }
        catch (TenantImportRetryException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // Nothing from the exception goes further: the queue stores a thrown message and logs it.
            logger.LogWarning("Tenant import {JobId} had a run fail ({Error})", jobId, e.GetType().Name);
            throw new TenantImportRetryException();
        }
    }

    private async Task<bool> RunLockedAsync(Run run, CancellationToken ct)
    {
        // A finished import only has the activation left, which reads nothing from the archive and writes no row. A deleted
        // file, a retired writer or an unset folder must not fail it now.
        var activateOnly = run.Job.Phase == TenantImportPhase.Activate;
        if (!activateOnly && !writer.Available)
        {
            throw new TenantImportStopException(TenantImportMessages.NotAvailable);
        }

        var options = TenantImportOptions.From(configuration);
        if (!activateOnly && !options.Configured)
        {
            throw new TenantImportStopException(TenantImportMessages.NotConfigured);
        }

        await using var guard = await TenantWriteGuard.TakeForImportAsync(store, run.Slug, ct);
        if (guard.Refusal is not null)
        {
            // A held lock passes. A handle that is gone or being erased does not.
            throw guard.LockHeld ? new TenantImportRetryException() : new TenantImportStopException(TenantImportMessages.TenantGone);
        }

        await CheckTenantAsync(run, ct);
        await CheckRequesterAsync(run, ct);
        if (!activateOnly)
        {
            await OpenArchiveAsync(run, options, ct);
        }

        if (run.Job.State == TenantImportState.Queued)
        {
            run.Job = await UpdateAsync(run.Slug, run.Job.Id, (_, j) => { j.State = TenantImportState.Running; return Task.CompletedTask; }, ct);
        }

        if (run.Job.Phase == TenantImportPhase.Verify && !await VerifyAsync(run, ct))
        {
            return true;
        }

        if (run.Job.Phase == TenantImportPhase.Write && !await WriteAsync(run, ct))
        {
            return true;
        }

        await ActivateAsync(run, ct);
        return false;
    }

    /// <summary>The claimed row is the one the job claimed and is still Suspended. Read each run, because anything may have written it.</summary>
    private async Task CheckTenantAsync(Run run, CancellationToken ct)
    {
        var tenant = await FindTenantAsync(run.Slug, ct);
        if (tenant is null || tenant.Status == TenantStatus.Erased || tenant.Erasure is not null)
        {
            throw new TenantImportStopException(TenantImportMessages.TenantGone);
        }

        if (tenant.Id != run.Job.TenantRowId || tenant.Status != TenantStatus.Suspended)
        {
            throw new TenantImportStopException(TenantImportMessages.TenantChanged);
        }
    }

    /// <summary>The person who started the job still exists, is not blocked, and holds manage_tenants through their own global roles.</summary>
    private async Task CheckRequesterAsync(Run run, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var user = await session.LoadAsync<User>(run.Job.RequestedBy, ct);
        if (user is null || user.BlockedAt is not null
            || !await PlatformScope.HoldsGloballyAsync(
                session, PrincipalOf(run.Job), configuration, SystemCapabilities.ManageTenants, ["SuperAdmin"], ct))
        {
            throw new TenantImportStopException(TenantImportMessages.RequesterGone);
        }
    }

    /// <summary>A principal that carries the requester's id and name and nothing else, so it grants nothing.</summary>
    private static ClaimsPrincipal PrincipalOf(TenantImportJob job)
    {
        var claims = new List<Claim> { new("UserId", job.RequestedBy.ToString()) };
        if (job.RequestedByName is { } name)
        {
            claims.Add(new Claim("Username", name));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "tenant-import"));
    }

    /// <summary>
    /// Opens the file read only and checks it is the file the job started with: a regular file of the same length whose
    /// manifest has the same hash, still accepted by this host, with every source the job started with still known.
    /// </summary>
    private async Task OpenArchiveAsync(Run run, TenantImportOptions options, CancellationToken ct)
    {
        var stream = OpenFile(options, run.Job.File);
        run.Own(stream);
        if (stream.Length != run.Job.ArchiveBytes)
        {
            throw new TenantImportStopException(TenantImportMessages.Changed);
        }

        run.Limits = TenantExportOptions.From(configuration);
        var (read, zip) = await Task.Run(() => TenantImportArchive.ReadOpen(stream, run.Limits.PartMaxBytes, ct), ct);
        run.Own(read.Manifest);
        run.Own(zip);
        if (!read.Readable)
        {
            throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }

        if (!string.Equals(read.ManifestSha256, run.Job.ManifestSha256, StringComparison.Ordinal))
        {
            throw new TenantImportStopException(TenantImportMessages.Changed);
        }

        // Asked each run: a file store that stopped importing since the start fails a job that lists the files, and does not write them half way.
        run.FilesImportable = fileHost.CanImport(run.Slug);
        var planned = TenantImportPlans.PlanRead(
            read, stream.Length, run.Slug, TenantImportHandleState.Free, run.Limits, walker, run.Job.ImportMembers, run.FilesImportable);
        if (!planned.Accepted || planned.Manifest is null)
        {
            throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }

        run.Manifest = planned.Manifest;
        run.FileEntries = TenantImportFiles.EntriesOf(planned.Manifest);
        run.Inventory = walker.Inventory();
        ResolveSources(run);
        run.Zip = zip!;
    }

    /// <summary>
    /// The file, opened. It has to exist, be a regular file and not be empty, checked before it is opened, because opening a
    /// named pipe waits for a writer. A file that is missing is a stop and one that cannot be opened for now is a retry.
    /// </summary>
    private static FileStream OpenFile(TenantImportOptions options, string file)
    {
        try
        {
            var info = new FileInfo(options.PathOf(file));
            if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length == 0)
            {
                throw new TenantImportStopException(TenantImportMessages.FileGone);
            }

            return new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.None);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new TenantImportStopException(TenantImportMessages.FileGone);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TenantImportRetryException();
        }
    }

    /// <summary>
    /// Each source the job started with is known to this host by name and document type and still has rows written, and the
    /// manifest still lists it with the parts the job counted. The sources a run reads come from here and never from the file.
    /// </summary>
    private static void ResolveSources(Run run)
    {
        foreach (var progress in run.Job.Sources)
        {
            var source = run.Inventory!.Sources.FirstOrDefault(s => s.Name == progress.Name);
            var policy = source is null ? null : CoreTenantImportPolicies.Decide(source, run.Inventory.ExportPolicyOf(source), run.Job.ImportMembers, run.FilesImportable);
            if (source is null || policy is not { WritesRows: true }
                || !string.Equals(source.DocumentType?.FullName, progress.DocumentType, StringComparison.Ordinal))
            {
                throw new TenantImportStopException(TenantImportMessages.NotAccepted);
            }

            var listed = run.Manifest!.Sources.FirstOrDefault(s => s.Name == progress.Name);
            if (listed is null || listed.Parts.Count != progress.PartsTotal)
            {
                throw new TenantImportStopException(TenantImportMessages.Changed);
            }

            run.Resolved[progress.Name] = (source, policy, listed);
        }
    }

    /// <summary>Marks the job failed with a fixed sentence and records the failure once, unless the job was cancelled meanwhile.</summary>
    private async Task FailAsync(string slug, Guid jobId, string reason, CancellationToken ct)
    {
        try
        {
            await UpdateAsync(slug, jobId, (session, job) => StopAsync(session, job, reason, ct), ct);
            logger.LogWarning("Tenant import {JobId} of {Tenant} was stopped: {Message}", jobId, slug, reason);
        }
        catch (TenantImportCancelledException)
        {
            // Cancelled while it was being stopped: the cancel stands, and no failure is recorded.
        }
        catch (Exception e) when (e is not (OperationCanceledException or TenantImportRetryException))
        {
            // The stop could not be written. The queue runs the job again, and the stop is found again.
            logger.LogWarning("Tenant import {JobId} could not record its stop ({Error})", jobId, e.GetType().Name);
            throw new TenantImportRetryException();
        }
    }

    private async Task StopAsync(IDocumentSession session, TenantImportJob job, string reason, CancellationToken ct)
    {
        job.State = TenantImportState.Failed;
        job.Message = TenantImportMessages.Stopped(reason);
        job.FinishedAt = clock.GetUtcNow();
        await RecordAsync(session, job, FailedAction, job.RequestedBy, job.RequestedByName, ct);
    }

    /// <summary>
    /// Records that a run failed. Before the queue's last attempt it says so on the job and the queue runs it again. On the
    /// last it finishes the job as failed, because the queue gives up at the same count. A job that is final is left as it is.
    /// </summary>
    /// <remarks>
    /// The count matches the queue's count for the record that is failing. A queued run stays one record, retried in place,
    /// until it queues its successor, so the count goes back to zero there (<see cref="TenantImportService.QueueAsync"/>)
    /// and not when a chunk commits: a run that commits a chunk and then fails is still the same record.
    /// </remarks>
    public async Task<bool> NoteFailureAsync(string slug, Guid jobId, int maxAttempts, CancellationToken ct)
    {
        var failed = false;
        try
        {
            await UpdateAsync(slug, jobId, async (session, job) =>
            {
                failed = false;
                job.FailedRuns++;
                if (job.FailedRuns >= maxAttempts)
                {
                    failed = true;
                    await StopAsync(session, job, TenantImportMessages.Failed, ct);
                    return;
                }

                job.Message = TenantImportMessages.Retrying;
            }, ct);
        }
        catch (TenantImportCancelledException)
        {
            return false;
        }

        return failed;
    }

    /// <summary>
    /// Stages the audit row of a job in the platform's audit, and not the handle's: an erase after a failure removes the
    /// handle's own, and the evidence has to survive it. Once for the job and the action. Counts and names this host
    /// declared, never a name, a text or a row from inside the archive.
    /// </summary>
    internal static async Task RecordAsync(
        IDocumentSession session, TenantImportJob job, string action, Guid? actorId, string? actorName, CancellationToken ct) =>
        await AuditLog.RecordOnceAsync(
            session, AuditId(job.Id, action), Tenant.DefaultSlug, action, actorId, actorName,
            AuditTarget, TenantScopes.SlugFor(session.TenantId), Metadata(job), null, ct);

    internal static Dictionary<string, object> Metadata(TenantImportJob job) => new()
    {
        ["jobId"] = job.Id,
        ["requestedBy"] = job.RequestedBy,
        ["file"] = job.File,
        ["manifestSha256"] = job.ManifestSha256,
        ["consistent"] = job.Consistent,
        ["enableWorkflows"] = job.EnableWorkflows,
        ["importMembers"] = job.ImportMembers,
        ["rows"] = job.Sources.Sum(s => s.Done),
        ["sources"] = job.Sources.ToDictionary(s => s.Name, s => s.Done),
    };

    /// <summary>
    /// Changes the job in a session of its own and saves once. The job is loaded in that session, so the save is checked
    /// against the version the load saw, and a write that landed in between (a cancel, another run) is refused. The change
    /// stages anything else that has to commit with it. A conflict reads the job again, and a job that is final or gone
    /// ends the run; a second conflict is a fixed stop. Never writes a final job.
    /// </summary>
    private async Task<TenantImportJob> UpdateAsync(
        string slug, Guid jobId, Func<IDocumentSession, TenantImportJob, Task> change, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var session = store.LightweightSession(TenantScopes.TenantIdFor(slug));
            var job = await session.LoadAsync<TenantImportJob>(jobId, ct);
            if (job is null || job.IsFinal())
            {
                throw new TenantImportCancelledException();
            }

            await change(session, job);
            job.UpdatedAt = clock.GetUtcNow();
            session.Store(job);
            try
            {
                await session.SaveChangesAsync(ct);
                return job;
            }
            catch (Exception e) when (ConcurrencyConflict.Is(e))
            {
                if (attempt > 0)
                {
                    throw new TenantImportStopException(TenantImportMessages.Conflict);
                }
            }
        }
    }

    private async Task<TenantImportJob?> LoadAsync(string slug, Guid jobId, CancellationToken ct)
    {
        await using var session = store.QuerySession(TenantScopes.TenantIdFor(slug));
        return await session.LoadAsync<TenantImportJob>(jobId, ct);
    }

    private async Task<Tenant?> FindTenantAsync(string slug, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        return await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct);
    }

    /// <summary>One run's state: what it holds open, and the job as it was last committed.</summary>
    private sealed class Run(string slug, TenantImportJob job, TimeSpan budget, Stopwatch clock) : IDisposable
    {
        private readonly List<IDisposable> _owned = [];

        public string Slug { get; } = slug;

        public TenantImportJob Job { get; set; } = job;

        public Stopwatch Clock { get; } = clock;

        public TimeSpan Budget { get; } = budget;

        /// <summary>Units of work this run has finished: a verified part or a committed chunk.</summary>
        public int Units { get; set; }

        /// <summary>Chunks this run has committed.</summary>
        public int Chunks { get; set; }

        public TenantExportOptions Limits { get; set; } = null!;

        public TenantImportManifest? Manifest { get; set; }

        /// <summary>Whether this host's file store imports files, as asked when the run opened the archive.</summary>
        public bool FilesImportable { get; set; }

        /// <summary>The manifest's entries that hold file bytes, by path.</summary>
        public Dictionary<string, TenantImportManifest.Entry> FileEntries { get; set; } = [];

        public TenantDocumentInventory? Inventory { get; set; }

        public ZipArchive Zip { get; set; } = null!;

        /// <summary>The part the last chunk of this run was reading, with the source and part it belongs to. Kept so the next chunk does not read the part from its start again.</summary>
        public (string Source, int Part, TenantImportPartReader Reader)? OpenPart { get; set; }

        /// <summary>Closes the kept part reader, so the next chunk opens the part again from the stored cursor.</summary>
        public void DropPart()
        {
            OpenPart?.Reader.Dispose();
            OpenPart = null;
        }

        /// <summary>This host's source and decision, and the manifest's list of parts, for each source of the job.</summary>
        public Dictionary<string, (TenantRowSource Source, TenantImportPolicy Policy, TenantImportManifest.Source Listed)> Resolved { get; } =
            new(StringComparer.Ordinal);

        /// <summary>True once the slice is spent and a unit was done, so a run always finishes one unit when work is left.</summary>
        public bool OutOfTime => Units > 0 && Clock.Elapsed >= Budget;

        public void Own(IDisposable? resource)
        {
            if (resource is not null)
            {
                _owned.Add(resource);
            }
        }

        public void Dispose()
        {
            DropPart();
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
        }
    }
}
