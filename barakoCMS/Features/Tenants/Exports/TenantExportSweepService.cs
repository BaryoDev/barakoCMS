using barakoCMS.Infrastructure.Multitenancy;
using Marten;

namespace barakoCMS.Features.Tenants.Exports;

/// <summary>
/// Removes the archives whose time is up, marks them Expired, fails a job that never finished, and deletes the
/// records of old finished jobs, in every tenant that holds one.
/// </summary>
/// <remarks>
/// An expired archive already answers 410, so this removes the bytes and not the access. It is safe on two
/// nodes at once: removing a file that is gone does nothing, and a job stored twice with the same state is the
/// same row. A tenant that fails to sweep is logged and skipped. Temporary archives and work folders that were last
/// written to more than a day ago are removed too, unless their job is queued or running, so a crash leaves no
/// files behind. This looks at the folder name and the file times, and does not read a job to decide a file is a stray.
/// </remarks>
internal sealed class TenantExportSweepService(
    IDocumentStore store,
    TenantExportService service,
    TenantExportRunner runner,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<TenantExportSweepService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    /// <summary>How long the record of a finished export stays after it ended.</summary>
    private static readonly TimeSpan RecordRetention = TimeSpan.FromDays(7);

    internal const string StaleMessage = "The export did not finish in time and was stopped.";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var changed = await SweepAsync(stoppingToken);
                    if (changed > 0)
                    {
                        logger.LogInformation("Tenant export sweep: {Count} archive(s) or record(s) removed or ended", changed);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "The tenant export sweep failed; it runs again next interval");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>One pass over every tenant. Public to the tests so they drive it without the timer.</summary>
    /// <returns>How many jobs it expired, failed or deleted, and how many stray folders it removed.</returns>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var changed = 0;
        foreach (var tenantId in await TenantPartitions.ListAsync(
                     store, configuration, "select distinct tenant_id from public.mt_doc_tenant_export_jobs", ct))
        {
            try
            {
                changed += await SweepTenantAsync(TenantScopes.SlugFor(tenantId), now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The tenant export sweep failed for one tenant; the rest are swept");
            }
        }

        return changed + await SweepStraysAsync(ct);
    }

    private async Task<int> SweepTenantAsync(string slug, DateTimeOffset now, CancellationToken ct)
    {
        await using var read = store.QuerySession(TenantScopes.TenantIdFor(slug));
        var jobs = await read.Query<TenantExportJob>().ToListAsync(ct);
        var changed = 0;
        foreach (var job in jobs)
        {
            if (job.State == TenantExportState.Completed && job.ExpiresAt is { } expires && expires <= now)
            {
                await service.ExpireAsync(slug, job, TenantExportMessages.Expired, ct);
                changed++;
            }
            else if (job.IsActive() && now - job.UpdatedAt > TenantExportService.StaleAfter)
            {
                await runner.FailAsync(slug, job, StaleMessage, ct);
                changed++;
            }
            else if (job.State is TenantExportState.Failed or TenantExportState.Expired && now - (job.FinishedAt ?? job.UpdatedAt) > RecordRetention)
            {
                await using var write = store.LightweightSession(TenantScopes.TenantIdFor(slug));
                write.Delete<TenantExportJob>(job.Id);
                await write.SaveChangesAsync(ct);
                changed++;
            }
        }

        return changed;
    }

    /// <summary>
    /// Temporary archives and work folders under the export directory that nothing has written to for a day, and whose job
    /// is not queued or running. A running job is skipped whatever the file times say.
    /// </summary>
    private async Task<int> SweepStraysAsync(CancellationToken ct)
    {
        var options = TenantExportOptions.From(configuration);
        if (!options.Configured || !Directory.Exists(options.Directory))
        {
            return 0;
        }

        var removed = 0;
        var limit = clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(1);
        foreach (var tenantDirectory in Directory.EnumerateDirectories(options.Directory!))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(tenantDirectory).Where(p => IsStray(p, limit)))
            {
                if (await IsActiveAsync(Path.GetFileName(tenantDirectory), path, ct))
                {
                    continue;
                }

                TenantExportRunner.TryDelete(path);
                TenantExportRunner.TryDeleteDirectory(path);
                removed++;
            }
        }

        return removed;
    }

    /// <summary>Whether the job a file or folder is named for is still queued or running.</summary>
    private async Task<bool> IsActiveAsync(string handle, string path, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        if (!Guid.TryParseExact(name.Split('.')[0], "N", out var jobId) || !TenantHandles.IsValidHandle(handle))
        {
            return false;
        }

        await using var session = store.QuerySession(TenantScopes.TenantIdFor(handle));
        return await session.LoadAsync<TenantExportJob>(jobId, ct) is { } job && job.IsActive();
    }

    /// <summary>
    /// A folder's own time moves only when something is added or removed directly in it, so a part written two levels
    /// down does not change it. The newest time of anything under it is what says whether it is still being written.
    /// </summary>
    internal static bool IsStray(string path, DateTime limit) =>
        (path.EndsWith(".tmp", StringComparison.Ordinal) || path.EndsWith(".work", StringComparison.Ordinal))
        && NewestWriteUtc(path) < limit;

    private static DateTime NewestWriteUtc(string path)
    {
        var newest = Directory.GetLastWriteTimeUtc(path);
        if (Directory.Exists(path))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
            {
                var time = File.GetLastWriteTimeUtc(entry);
                if (time > newest)
                {
                    newest = time;
                }
            }
        }

        return newest;
    }
}
