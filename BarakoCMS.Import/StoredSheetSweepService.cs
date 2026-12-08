using barakoCMS.Infrastructure.Multitenancy;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Import;

/// <summary>
/// Deletes kept sheets whose time is up, in every tenant that holds one.
/// </summary>
/// <remarks>
/// An expired sheet already answers 404, so this is what removes the bytes from the database, not
/// what makes the id stop working. Deleting what is past its time is safe to run on two nodes at
/// once, so there is no lock: the second delete finds nothing.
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

    private const string PartitionsWithSheetsSql = "select distinct tenant_id from public.mt_doc_import_stored_sheets";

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
                        logger.LogInformation("Removed {Count} kept spreadsheet(s) whose time was up", removed);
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
            return await SweepTenantAsync(session, now, ct);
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

    /// <summary>Removes the expired sheets of the session's own tenant.</summary>
    public static async Task<int> SweepTenantAsync(IDocumentSession session, DateTimeOffset now, CancellationToken ct)
    {
        var removed = 0;
        while (true)
        {
            // Ids only: the bytes are what we are getting rid of, not what we want to read.
            var expired = await session.Query<StoredSheet>()
                .Where(s => s.ExpiresAt <= now)
                .Select(s => s.Id)
                .Take(BatchSize)
                .ToListAsync(ct);
            if (expired.Count == 0)
                return removed;

            foreach (var id in expired)
                session.Delete<StoredSheet>(id);

            await session.SaveChangesAsync(ct);
            removed += expired.Count;
        }
    }
}
