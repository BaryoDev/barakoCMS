using System.Security.Cryptography;
using System.Text;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Tenants.Exports;

internal enum TenantExportKind
{
    Ok,
    NotFound,

    /// <summary>Nothing was started, and <see cref="TenantExportResult.Message"/> says why. A 409.</summary>
    Refused,
}

internal sealed record TenantExportResult(TenantExportKind Kind, string? Message, TenantExportJob? Job, IReadOnlyList<string> Names)
{
    public static TenantExportResult Refuse(string message, IReadOnlyList<string>? names = null) => new(TenantExportKind.Refused, message, null, names ?? []);

    public static TenantExportResult Missing() => new(TenantExportKind.NotFound, null, null, []);
}

/// <summary>
/// Starts, reads, cancels and expires tenant exports. Every read and write of a job names the tenant, so an id
/// from another tenant finds nothing.
/// </summary>
internal sealed class TenantExportService(
    IDocumentStore store,
    TenantDocumentWalker walker,
    IServiceProvider services,
    IConfiguration configuration,
    TimeProvider clock,
    TenantExportRunner runner)
{
    private static readonly long StartLockKey =
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes("barakocms:tenant-export:start")));

    /// <summary>How long a queued run waits to be picked up before the queue drops it.</summary>
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromHours(24);

    /// <summary>How long a job that never finished is left before the sweep fails it.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    /// <summary>Tests only: false stores the job without queueing its run, so a test drives the runner itself and nothing else works on the job meanwhile.</summary>
    internal bool EnqueueRuns { get; set; } = true;

    public async Task<TenantExportResult> StartAsync(
        string slug, bool includeAudit, Guid actorId, string? actorName, CancellationToken ct)
    {
        var options = TenantExportOptions.From(configuration);
        if (!options.Configured)
        {
            return TenantExportResult.Refuse(TenantExportMessages.NotConfigured);
        }

        await using var registry = store.QuerySession();
        if (await registry.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct) is not { Status: not TenantStatus.Erased } tenant)
        {
            return TenantExportResult.Missing();
        }

        if (tenant.Erasure is not null)
        {
            return TenantExportResult.Refuse("An erase of this tenant has started, so it is not exported.");
        }

        var inventory = walker.Inventory();
        var unknown = new List<string>();
        unknown.AddRange(inventory.Unregistered.Select(t => $"undeclared document {t.FullName}"));
        unknown.AddRange(inventory.DisabledModules.Select(m => $"disabled module {m}"));
        unknown.AddRange(inventory.SkippedLibraries.Select(l => $"skipped library {l}"));
        unknown.AddRange(inventory.SourcesWithoutExportPolicy.Select(n => $"no export policy for {n}"));
        if (unknown.Count > 0)
        {
            return TenantExportResult.Refuse(
                "The tenant is not exported, because a place that can hold its rows is unknown here: " + string.Join("; ", unknown) + ".", unknown);
        }

        await using var lease = await AdvisoryLease.AcquireAsync(store, StartLockKey, ct);
        if (lease is null)
        {
            return TenantExportResult.Refuse("Another export is being started. Try again in a moment.");
        }

        if (await RunningAsync(slug, ct) is { } busy)
        {
            return TenantExportResult.Refuse(busy);
        }

        var counts = await walker.CountAsync(slug, ct);
        var job = NewJob(slug, includeAudit, actorId, actorName, counts, inventory);
        var refused = await CheckSizeAsync(slug, job, inventory, options, ct);
        if (refused is not null)
        {
            return refused;
        }

        await runner.RecordAsync(slug, job, TenantExportRunner.RequestedAction, TenantExportRunner.Metadata(job), ct);
        await using var session = store.LightweightSession(TenantScopes.TenantIdFor(slug));
        session.Store(job);
        if (EnqueueRuns)
        {
            await QueueOnAsync(session, slug, job.Id, null, ct);
        }

        await session.SaveChangesAsync(ct);
        return new TenantExportResult(TenantExportKind.Ok, null, job, []);
    }

    private TenantExportJob NewJob(
        string slug, bool includeAudit, Guid actorId, string? actorName, TenantDocumentCounts counts, TenantDocumentInventory inventory)
    {
        var now = clock.GetUtcNow();
        var job = new TenantExportJob
        {
            Id = Guid.NewGuid(),
            RequestedBy = actorId,
            RequestedByName = actorName,
            IncludeAudit = includeAudit,
            CreatedAt = now,
            UpdatedAt = now,
        };

        foreach (var count in counts.Counts)
        {
            var source = inventory.Sources.First(s => s.Name == count.Name);
            var policy = inventory.ExportPolicyOf(source)!;
            var written = policy.Writes(includeAudit);
            job.Sources.Add(new TenantExportSourceProgress
            {
                Name = count.Name,
                DocumentType = count.DocumentType?.FullName,
                KeyKind = count.Key.ToString(),
                Written = written,
                Projected = written && policy.Mode == TenantExportMode.IncludeProjected,
                Reason = written ? null : policy.NotWrittenReason,
                Total = count.Rows,
            });
        }

        return job;
    }

    /// <summary>The estimate against the cap and the free space, before anything is written. Null when the job may start.</summary>
    private async Task<TenantExportResult?> CheckSizeAsync(
        string slug, TenantExportJob job, TenantDocumentInventory inventory, TenantExportOptions options, CancellationToken ct)
    {
        long estimate = 0;
        foreach (var progress in job.Sources.Where(s => s.Written))
        {
            estimate += await inventory.Sources.First(s => s.Name == progress.Name).EstimateBytesAsync(store, slug, ct);
        }

        using (var scope = services.CreateScopeForTenant(slug))
        {
            foreach (var contributor in scope.ServiceProvider.GetServices<ITenantExportContributor>())
            {
                estimate += await contributor.EstimateBytesAsync(slug, ct);
            }
        }

        job.EstimatedBytes = estimate;
        if (estimate > options.MaxBytes)
        {
            return TenantExportResult.Refuse(
                $"The archive would be about {estimate} bytes, over the {options.MaxBytes} bytes this deployment allows (Tenants:Export:MaxBytes).");
        }

        try
        {
            Directory.CreateDirectory(new TenantExportPaths(options.Directory!).TenantDirectory(slug));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return TenantExportResult.Refuse("The export directory cannot be written to.");
        }

        return TenantExportRunner.FreeBytes(options.Directory!) is { } free && free < estimate * 2 + options.PartMaxBytes
            ? TenantExportResult.Refuse(TenantExportMessages.NoDisk)
            : null;
    }

    /// <summary>Why another export cannot start now (this tenant has one, or the deployment is at its limit), or null.</summary>
    private async Task<string?> RunningAsync(string slug, CancellationToken ct)
    {
        var options = TenantExportOptions.From(configuration);
        var active = 0;
        foreach (var tenantId in await TenantPartitions.ListAsync(
                     store, configuration, "select distinct tenant_id from public.mt_doc_tenant_export_jobs", ct))
        {
            await using var session = store.QuerySession(tenantId);
            var here = await session.Query<TenantExportJob>()
                .CountAsync(j => j.State == TenantExportState.Queued || j.State == TenantExportState.Running, ct);
            if (here > 0 && TenantScopes.SlugFor(tenantId) == slug)
            {
                return "An export of this tenant is already queued or running.";
            }

            active += here;
        }

        return active >= options.MaxRunning
            ? $"{active} export(s) are queued or running, which is the most this deployment allows at once (Tenants:Export:MaxRunning)."
            : null;
    }

    /// <summary>Tests only: runs after the write of <see cref="QueueAsync"/> is staged and before it is saved, so a test can cancel in that window.</summary>
    internal Func<Task>? BeforeQueueWrite { get; set; }

    /// <summary>Tests only: runs between the version read and the job read of <see cref="QueueAsync"/>, so a test can cancel in that window.</summary>
    internal Func<Task>? BetweenQueueReads { get; set; }

    /// <summary>
    /// Queues another run of a job that has work left, and clears the count of failed runs in the same save. The queue
    /// counts attempts per run it holds, and this starts a new one, so the count starts again with it.
    /// </summary>
    /// <remarks>
    /// The job mapping is optimistic, so the clearing names a version, and the version is read before the job: a cancel
    /// that lands after the version read makes it stale and the database refuses the write, and one before it is seen
    /// in the job. A refused save holds neither the clearing nor the queued run. The job is read again, and a job that
    /// is cancelled, finished or gone is left as it is and nothing is queued. A cancel that lands after the job was
    /// read and with no count to clear (so no version named) can still leave a queued run behind. It ends at once,
    /// because the run reads the job first and stops on a final one.
    /// </remarks>
    public async Task QueueAsync(string slug, Guid jobId, TimeSpan? delay, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var session = store.LightweightSession(TenantScopes.TenantIdFor(slug));
            var version = await TenantExportRunner.StoredVersionAsync(session, jobId, ct);
            if (BetweenQueueReads is { } between)
            {
                await between();
            }

            var job = await session.LoadAsync<TenantExportJob>(jobId, ct);
            if (version is null || job is null || job.IsFinal())
            {
                return;
            }

            if (job.FailedRuns > 0)
            {
                job.FailedRuns = 0;
                session.UpdateExpectedVersion(job, version.Value);
            }

            await QueueOnAsync(session, slug, jobId, delay, ct);
            if (BeforeQueueWrite is { } hook)
            {
                await hook();
            }

            try
            {
                await session.SaveChangesAsync(ct);
                return;
            }
            catch (Exception e) when (ConcurrencyConflict.Is(e) && attempt < 2)
            {
                // The job was written after it was read. Read it again: a cancel ends this, anything else is retried.
            }
        }
    }

    private static async Task QueueOnAsync(IDocumentSession session, string slug, Guid jobId, TimeSpan? delay, CancellationToken ct)
    {
        using (JobEnqueue.On(session))
        {
            await new TenantExportCommand { TenantId = TenantScopes.TenantIdFor(slug), JobId = jobId }.QueueJobAsync(
                delay is { } wait ? DateTime.UtcNow.Add(wait) : null, DateTime.UtcNow.Add(QueueLifetime), ct);
        }
    }

    /// <summary>The job of the tenant, or null. A job of another tenant is never found, because the session is the tenant's.</summary>
    public async Task<TenantExportJob?> FindAsync(string slug, Guid jobId, CancellationToken ct)
    {
        await using var session = store.QuerySession(TenantScopes.TenantIdFor(slug));
        return await session.LoadAsync<TenantExportJob>(jobId, ct);
    }

    /// <summary>Removes the archive and the work folder of a job and marks it Expired, which is also how a running export is cancelled.</summary>
    public async Task<TenantExportJob> ExpireAsync(string slug, TenantExportJob job, string message, CancellationToken ct)
    {
        var options = TenantExportOptions.From(configuration);
        if (options.Configured)
        {
            var paths = new TenantExportPaths(options.Directory!);
            TenantExportRunner.TryDelete(paths.Archive(slug, job.Id));
            TenantExportRunner.TryDelete(paths.TempArchive(slug, job.Id));
            TenantExportRunner.TryDeleteDirectory(paths.WorkDirectory(slug, job.Id));
        }

        // The job mapping is optimistic, so a write has to name the version it read. The cancel always wins over a runner:
        // it reads the stored job again and writes with that version, and does so again if the runner wrote in between.
        for (var attempt = 0; ; attempt++)
        {
            await using var session = store.LightweightSession(TenantScopes.TenantIdFor(slug));
            var stored = await session.LoadAsync<TenantExportJob>(job.Id, ct);
            if (stored is null)
            {
                return job;
            }

            var now = clock.GetUtcNow();
            stored.State = TenantExportState.Expired;
            stored.Message = message;
            stored.ExpiresAt = null;
            stored.FinishedAt ??= now;
            stored.UpdatedAt = now;
            session.UpdateExpectedVersion(stored, (await session.MetadataForAsync(stored, ct)).CurrentVersion);
            try
            {
                await session.SaveChangesAsync(ct);
                return stored;
            }
            catch (Exception e) when (ConcurrencyConflict.Is(e) && attempt < 4)
            {
                // The runner saved after this read. Read again and write over it.
            }
        }
    }

    /// <summary>Opens the archive of a completed job for reading, or null when the file is gone.</summary>
    public FileStream? OpenArchive(string slug, TenantExportJob job)
    {
        var options = TenantExportOptions.From(configuration);
        if (!options.Configured)
        {
            return null;
        }

        var path = new TenantExportPaths(options.Directory!).Archive(slug, job.Id);
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // Removed by a DELETE or the sweep after the job was read, which is the same answer as a file that is gone.
            return null;
        }
    }

    /// <summary>Records a download in the exported tenant's audit.</summary>
    public async Task RecordDownloadAsync(string slug, TenantExportJob job, Guid actorId, string? actorName, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        await AuditLog.RecordAsync(session, slug, TenantExportRunner.DownloadedAction, actorId, actorName,
            TenantExportRunner.AuditTarget, job.Id.ToString(), TenantExportRunner.Metadata(job), ct: ct);
        await session.SaveChangesAsync(ct);
    }
}
