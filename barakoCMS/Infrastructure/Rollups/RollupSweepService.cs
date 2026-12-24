using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using JasperFx;
using Marten;

namespace barakoCMS.Infrastructure.Rollups;

/// <summary>
/// Wakes every few minutes and runs the rollup sweep for the default partition, when it is served,
/// and for each active tenant that has a rollup field or an unfinished sweep, asked in one query. With
/// database enforcement on, every active tenant is visited. A partition whose sweep fails is logged, and the rest still run. A
/// tick that fails before any partition runs, such as a failed read of the tenant list, is logged,
/// and the next tick runs as usual, so a database blip never stops the host.
/// </summary>
/// <remarks>
/// The tick is short so a sweep that stopped part way, or a tenant whose local day just turned,
/// is picked up soon. A visit on a day that is done costs one read. A visited tenant whose site
/// names a zone this server does not know is warned about once a day, not once a tick.
/// </remarks>
internal sealed class RollupSweepService(
    IDocumentStore store, IConfiguration configuration, ILogger<RollupSweepService> logger) : BackgroundService
{
    internal static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);

    internal static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);

    // Every rollup field, whatever its window: which day it is differs by tenant, and the sweep reads that.
    // The second half finishes a sweep whose rollups were removed part way.
    private const string TenantsWithRollupWorkSql =
        "select tenant_id from public.mt_doc_contenttypedefinition "
        + "where jsonb_path_exists(data, '$.Fields[*].Rollup ? (@.type() == \"object\")') "
        + "union select tenant_id from public.mt_doc_rollup_sweep_state where data ->> 'Done' = 'false'";

    private readonly RollupZoneWarnings _warnings = new();

    private readonly NarrowingFailures _narrowing = new(logger);

    /// <summary>What a tick's clocks read. Tests only.</summary>
    internal TimeProvider? SweepTime { get; set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await TickAsync(stoppingToken);
                await Task.Delay(Tick, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One tick that throws only on shutdown. Any other failure is logged.</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        try
        {
            await SweepAllAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError(e, "The rollup sweep tick failed, and the next one runs in {Tick}", Tick);
        }
    }

    /// <summary>One tick: every partition, each with its own clock.</summary>
    /// <returns>The number of headers marked across them.</returns>
    internal async Task<int> SweepAllAsync(CancellationToken ct)
    {
        var due = await TenantPartitions.NarrowAsync(
            store, configuration, await PartitionsAsync(ct), tenant => tenant ?? StorageConstants.DefaultTenantId,
            TenantsWithRollupWorkSql, _narrowing, ct);

        var marked = 0;
        foreach (var tenant in due)
        {
            try
            {
                marked += await RollupSweep.RunAsync(store, tenant, NewClock(SweepTime), ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogError(e, "The rollup sweep failed for tenant {Tenant}", tenant ?? "(default)");
            }
        }

        return marked;
    }

    /// <summary>A clock for one partition's sweep. Every clock shares the service's record of zone warnings.</summary>
    internal RollupClock NewClock(TimeProvider? time = null) => new(time, logger, _warnings);

    /// <summary>The default partition when it is served, then each active tenant, as the scheduled sweep lists them.</summary>
    internal async Task<List<string?>> PartitionsAsync(CancellationToken ct)
    {
        var partitions = new List<string?>();
        if (TenantPartitions.ServesDefaultPartition(configuration))
        {
            partitions.Add(null);
        }

        await using var query = store.QuerySession();
        var tenants = await query.Query<Tenant>().ToListAsync(ct);
        partitions.AddRange(tenants.Where(t => t.Status == TenantStatus.Active).Select(t => (string?)t.Slug));
        return partitions.Distinct().ToList();
    }
}
