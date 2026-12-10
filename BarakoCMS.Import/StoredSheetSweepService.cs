using barakoCMS.Infrastructure.Multitenancy;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Import;

/// <summary>
/// Deletes kept sheets whose time is up, and finished import jobs past their retention, in every
/// tenant that holds one.
/// </summary>
/// <remarks>
/// An expired sheet already answers 404, so this is what removes the bytes from the database, not
/// what makes the id stop working. Deleting what is past its time is safe to run on two nodes at
/// once, so there is no lock: the second delete finds nothing.
///
/// A sheet a background import took is deleted at its time like any other. A job that has not
/// finished by then can never finish, so it is marked failed in the same save, and its status says so
/// instead of staying queued for ever.
///
/// A tenant that fails to sweep is logged and skipped, so one bad partition does not stop the rest
/// from being swept. Each tenant is swept through a session of its own. Under database tenancy a bare connection sees
/// no rows at all, and the partitions come from <see cref="TenantPartitions"/> for that reason.
/// </remarks>
internal sealed class StoredSheetSweepService(
    IDocumentStore store,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<StoredSheetSweepService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);

    /// <summary>Rows deleted in one save, so a pass over a large backlog does not hold one big transaction.</summary>
    private const int BatchSize = 200;

    private const string PartitionsWithSheetsSql =
        "select tenant_id from public.mt_doc_import_stored_sheets union select tenant_id from public.mt_doc_import_jobs";

    internal const string ExpiredMessage = "The kept sheet expired before the import finished, so it could not go on.";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var removed = await SweepAllTenantsAsync(
                        store, configuration, clock.GetUtcNow(), stoppingToken, logger);
                    if (removed > 0)
                        logger.LogInformation("Removed {Count} kept spreadsheet(s) and finished import job(s) whose time was up", removed);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "The kept spreadsheet sweep failed; it runs again next interval");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping. A cancellation that is not the host stopping is not swallowed here.
        }
    }

    /// <summary>
    /// One pass over every tenant. Public to the tests so they drive it without the timer, and
    /// <paramref name="sweepTenant"/> is theirs too, to make one tenant fail.
    /// </summary>
    /// <returns>How many sheets were removed.</returns>
    public static async Task<int> SweepAllTenantsAsync(
        IDocumentStore store, IConfiguration configuration, DateTimeOffset now, CancellationToken ct,
        ILogger? logger = null, Func<string, Task<int>>? sweepTenant = null)
    {
        sweepTenant ??= async tenantId =>
        {
            await using var session = store.LightweightSession(tenantId);
            return await SweepTenantAsync(session, now, ct, ImportLimits.JobRetentionDays(configuration));
        };

        var removed = 0;
        foreach (var tenantId in await TenantPartitions.ListAsync(store, configuration, PartitionsWithSheetsSql, ct))
        {
            try
            {
                removed += await sweepTenant(tenantId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger?.LogError(ex, "Kept spreadsheets in tenant {Tenant} were not swept; the other tenants go on", tenantId);
            }
        }

        return removed;
    }

    /// <summary>
    /// Removes the expired sheets of the session's own tenant, fails the unfinished jobs that held
    /// them, and removes finished jobs older than <paramref name="jobRetentionDays"/>.
    /// </summary>
    public static async Task<int> SweepTenantAsync(
        IDocumentSession session, DateTimeOffset now, CancellationToken ct,
        int jobRetentionDays = ImportLimits.DefaultJobRetentionDays)
    {
        var removed = 0;
        while (true)
        {
            var expired = await ExpiredAsync(session, now, ct);
            if (expired.Count == 0)
                break;

            await FailUnfinishedAsync(session, expired.Select(s => s.JobId).OfType<Guid>().ToList(), now, ct);
            foreach (var sheet in expired)
                session.Delete<StoredSheet>(sheet.Id);

            await session.SaveChangesAsync(ct);
            removed += expired.Count;
        }

        return removed + await RemoveFinishedJobsAsync(session, now.AddDays(-jobRetentionDays), ct);
    }

    /// <summary>
    /// One batch of the tenant's expired sheets, with the job each holds. Ids only: the bytes are what
    /// we are getting rid of, not what we want to read. The expiry is read from its column. A row whose
    /// column is empty (a table altered where the migration could not fill it in, which happens under
    /// database tenancy) is judged by the expiry in its document, so it is not kept for ever.
    /// </summary>
    private static async Task<List<(Guid Id, Guid? JobId)>> ExpiredAsync(
        IDocumentSession session, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await session.AdvancedSql.QueryAsync<string>(
            $"select id::text || ',' || coalesce(data ->> 'JobId', '') from {session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets "
          + "where tenant_id = ? and (expires_at <= ? or (expires_at is null and (data ->> 'ExpiresAt')::timestamptz <= ?)) "
          + $"limit {BatchSize}",
            ct, session.TenantId, now.ToUniversalTime(), now.ToUniversalTime());
        return rows
            .Select(row => row.Split(','))
            .Select(parts => (Guid.Parse(parts[0]), parts[1].Length == 0 ? (Guid?)null : Guid.Parse(parts[1])))
            .ToList();
    }

    /// <summary>
    /// Fails the jobs that held an expired sheet and have not finished. Each one is taken under the
    /// lock the runner's batch holds, and read again under it, so a batch that commits first has
    /// its cursor and counts kept and one that comes after finds the job final and writes nothing.
    /// </summary>
    private static async Task FailUnfinishedAsync(
        IDocumentSession session, List<Guid> jobIds, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var id in jobIds)
        {
            await ImportRunner.LockAsync(session, id, ct);
            if (await session.LoadAsync<ImportJob>(id, ct) is not { } job || job.IsFinal())
            {
                await session.SaveChangesAsync(ct);
                continue;
            }

            job.State = ImportJobState.Failed;
            job.Message = ExpiredMessage;
            job.FinishedAt = job.UpdatedAt = now;
            session.Store(job);
            await session.SaveChangesAsync(ct);
        }
    }

    private static async Task<int> RemoveFinishedJobsAsync(IDocumentSession session, DateTimeOffset cutoff, CancellationToken ct)
    {
        var removed = 0;
        while (true)
        {
            var old = await session.Query<ImportJob>()
                .Where(j => j.FinishedAt != null && j.FinishedAt <= cutoff)
                .Select(j => j.Id)
                .Take(BatchSize)
                .ToListAsync(ct);
            if (old.Count == 0)
                return removed;

            foreach (var id in old)
                session.Delete<ImportJob>(id);

            await session.SaveChangesAsync(ct);
            removed += old.Count;
        }
    }
}
