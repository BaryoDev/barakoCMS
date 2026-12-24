using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Infrastructure.Tracing;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Infrastructure.Sync;

/// <summary>
/// Runs every collection sync that is due, across every tenant.
/// </summary>
/// <remarks>
/// The same shape as <see cref="Services.ScheduledContentService"/>, deliberately: a
/// <see cref="BackgroundService"/> on a fixed tick, a Postgres advisory lock so one instance sweeps,
/// a session per tenant, and a bound on how much one tick will do. Two instances both sweeping would
/// mean every source called twice as often as configured and two writers on the same entry.
///
/// Each sync is run inside a tenant-bound scope rather than against a session opened off the store,
/// because the work needs the request composer, the connector fetcher and the content writer, and
/// all three are scoped services that have to see the same session and the same partition.
/// </remarks>
internal sealed class CollectionSyncService(
    IServiceProvider services,
    IDocumentStore store,
    IConfiguration configuration,
    ILogger<CollectionSyncService> logger) : BackgroundService
{
    /// <summary>
    /// How often due syncs are looked for, which is not how often any sync runs.
    /// </summary>
    /// <remarks>
    /// A sync's own <c>IntervalMinutes</c> decides that, and the shortest one allowed is five
    /// minutes. The tick only has to be finer than the shortest interval for a sync to run close to
    /// when it is due.
    /// </remarks>
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A Postgres advisory lock key, arbitrary but fixed, identifying this sweep across instances.
    /// </summary>
    /// <remarks>
    /// Its own key, not shared with the scheduled content sweep. Sharing one would make the two
    /// exclude each other, so a long sync would hold up scheduled publishing for no reason.
    /// </remarks>
    private const long SweepLockKey = 8_242_026_794L;

    /// <summary>How many syncs one tick will run before leaving the rest to the next one.</summary>
    /// <remarks>
    /// Each one is an outbound call and up to <c>MaxEntries</c> writes, so an instance that has just
    /// started, with every sync in every tenant due at once, must not try to do all of them in one
    /// tick while holding the lock.
    /// </remarks>
    public const int MaxSyncsPerSweep = 20;

    /// <summary>How many sync definitions one tenant's query loads.</summary>
    private const int MaxSyncsPerTenant = 200;

    // The tenants SweepTenantAsync can find a sync in. Which of those are due is left to it.
    private const string TenantsWithEnabledSyncsSql =
        "select distinct tenant_id from public.mt_doc_collection_syncs where data ->> 'Enabled' is distinct from 'false'";

    private readonly NarrowingFailures _narrowing = new(logger);

    /// <summary>Whether the scheduled sweep runs at all.</summary>
    /// <remarks>
    /// True by default and by omission, so a deployment that upgrades and configures a sync gets the
    /// schedule it configured. Set false where the schedule is not wanted: a staging copy of a
    /// production database would otherwise call every one of production's providers on production's
    /// interval. A sync can still be run from the API with this off, which is the difference between
    /// turning the schedule off and disabling the sync.
    /// </remarks>
    public const string EnabledKey = "CollectionSyncs:Enabled";

    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue(EnabledKey, true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Asked again here, not only at registration. Registration reads configuration before a
        // source added later in host building is applied, which is how a test host that turned the
        // schedule off still swept every minute and ran a sync between a test saving it and running it.
        if (!IsEnabled(configuration))
        {
            logger.LogInformation("Collection sync schedule is off ({Key}=false).", EnabledKey);
            return;
        }

        logger.LogInformation("Collection sync service started. Sweep interval: {Interval}", SweepInterval);

        // Let the app, the Marten schema and the projection daemon warm up before the first sweep,
        // the same delay the scheduled content sweep takes for the same reason.
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TrySweepAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error during collection sync sweep");
            }

            await Task.Delay(SweepInterval, stoppingToken);
        }

        logger.LogInformation("Collection sync service stopped");
    }

    /// <summary>Runs the due syncs in every partition, if this instance can take the lock.</summary>
    /// <returns>True if this instance swept every partition, false if another one was already sweeping or this one lost the lock partway.</returns>
    public async Task<bool> TrySweepAsync(DateTime nowUtc, CancellationToken ct)
    {
        using var span = BarakoTracing.StartSweep(BarakoTracing.CollectionSyncSweepSpan);
        await using var lease = await AdvisoryLease.AcquireAsync(store, SweepLockKey, ct);
        span?.SetTag(BarakoTracing.SweepHeldTag, lease is not null);
        if (lease is null)
        {
            logger.LogDebug("Another instance is running collection syncs; skipping this tick.");
            return false;
        }

        if (lease.PoolerSuspected)
        {
            AdvisoryLease.ReportPooler(logger, SweepLockKey);
            if (AdvisoryLease.RefuseBehindPooler(configuration))
            {
                return false;
            }
        }

        if (AfterLockHeld is { } hook)
        {
            await hook(ct);
        }

        return await SweepHeldAsync(nowUtc, lease, ct);
    }

    /// <summary>Runs once the lock is held and before the first tenant. Tests only.</summary>
    internal Func<CancellationToken, Task>? AfterLockHeld { get; set; }

    private async Task<bool> SweepHeldAsync(DateTime nowUtc, AdvisoryLease lease, CancellationToken ct)
    {
        // null is the default partition, where a single-deployment site keeps its content; named
        // slugs are the path-based tenants. In Multi the default partition belongs to no tenant and
        // is left as it is.
        var partitions = new List<string?>();
        if (TenantPartitions.ServesDefaultPartition(configuration))
            partitions.Add(null);

        await using (var query = store.QuerySession())
        {
            var tenants = await query.Query<Tenant>().ToListAsync(ct);
            partitions.AddRange(tenants.Where(t => t.Status == TenantStatus.Active).Select(t => (string?)t.Slug));
        }

        var due = await TenantPartitions.NarrowAsync(
            store, configuration, partitions.Distinct().ToList(),
            slug => TenantScopes.TenantIdFor(TenantScopes.SlugFor(slug)), TenantsWithEnabledSyncsSql, _narrowing, ct);

        var budget = MaxSyncsPerSweep;

        foreach (var slug in due)
        {
            if (budget <= 0) break;

            if (!await lease.IsHeldAsync(ct))
            {
                logger.LogWarning("The collection sync sweep lost its advisory lock; stopping before tenant {Tenant}",
                    slug ?? "(default)");
                return false;
            }

            budget -= await SweepTenantAsync(slug, nowUtc, budget, ct, lease.IsHeldAsync);
        }

        // SweepTenantAsync stops a tenant early when the lock is gone but only reports a count, so
        // ask once more: a sweep that lost its lock partway did not cover every sync.
        if (!await lease.IsHeldAsync(ct))
        {
            logger.LogWarning("The collection sync sweep lost its advisory lock before it finished");
            return false;
        }

        return true;
    }

    /// <summary>Runs up to <paramref name="budget"/> due syncs in one partition.</summary>
    /// <param name="sweepHeld">
    /// Asks whether the sweep's own lock is still held, before each sync. Null when the caller holds
    /// none, which is a test calling this directly.
    /// </param>
    /// <returns>
    /// How many were run. A sync that was left for a later tick is not one of them, so it takes
    /// nothing from what the caller has left for the tenants after this one.
    /// </returns>
    public async Task<int> SweepTenantAsync(
        string? martenTenantId, DateTime nowUtc, int budget, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? sweepHeld = null)
    {
        using var scope = services.CreateScopeForTenant(martenTenantId);
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        // Every due sync the tenant's bound lets in, not the first <budget> of them. A sync that is
        // left for later (its collection is locked, or it turns out not to be due any more) must
        // not take the place of one behind it, so the budget is spent in the loop, on runs.
        var due = (await session.Query<CollectionSync>()
                .Where(s => s.Enabled)
                .OrderBy(s => s.Slug)
                .Take(MaxSyncsPerTenant)
                .ToListAsync(ct))
            .Where(s => s.IsDue(nowUtc))
            .ToList();

        if (due.Count == 0) return 0;

        var runner = scope.ServiceProvider.GetRequiredService<ICollectionSyncRunner>();
        var run = 0;

        foreach (var sync in due)
        {
            if (run >= budget) break;

            ct.ThrowIfCancellationRequested();

            if (sweepHeld is not null && !await sweepHeld(ct))
            {
                logger.LogWarning(
                    "The collection sync sweep lost its advisory lock; stopping before sync {Slug} for tenant {Tenant}",
                    sync.Slug, martenTenantId ?? "(default)");
                break;
            }

            using var span = BarakoTracing.StartTenantWork(BarakoTracing.CollectionSyncRunSpan, session.TenantId);
            span?.SetTag(BarakoTracing.CollectionSyncIdTag, sync.Id.ToString());
            span?.SetTag(BarakoTracing.CollectionSyncOutcomeTag, "left");

            try
            {
                // Inside the try with the run: a lock that cannot be taken, a pool with no
                // connection to give for instance, must not stop the other syncs either.
                //
                // A run started from the API holds this while it works. The sync is left for a
                // later tick and not counted against the budget, since nothing was fetched or
                // written. Tried once, never waited for: a tick holds the sweep lock.
                await using var held = await CollectionSyncLock.TryAcquireAsync(
                    () => store.Storage.Database.CreateConnection(),
                    session.TenantId, sync.ContentType, TimeSpan.Zero, logger, ct);

                if (held is null)
                {
                    logger.LogInformation(
                        "Collection sync {Slug} for tenant {Tenant} left for a later tick: another run is filling '{ContentType}'",
                        sync.Slug, martenTenantId ?? "(default)", sync.ContentType);
                    continue;
                }

                // A run's own lock can be lost, with the connection it lives on, between taking it and
                // starting. Another run may be filling the collection by now, so this one stands down.
                if (!await held.IsHeldAsync(ct))
                {
                    logger.LogWarning(
                        "Collection sync {Slug} for tenant {Tenant} not run: the lock on '{ContentType}' was lost before it started",
                        sync.Slug, martenTenantId ?? "(default)", sync.ContentType);
                    continue;
                }

                // The due list was read once, before the first sync of this tenant ran, so this
                // copy can be minutes old. A run from the API may have finished since, or the sync
                // may have been edited, disabled or deleted, and the runner saves the whole document.
                var current = await session.LoadAsync<CollectionSync>(sync.Id, ct);

                if (current is null
                    || !current.IsDue(nowUtc)
                    || !string.Equals(current.ContentType, sync.ContentType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var outcome = await runner.RunAsync(current, ct);
                run++;
                span?.SetTag(BarakoTracing.CollectionSyncOutcomeTag, "ran");
                span?.SetTag(BarakoTracing.CollectionSyncCreatedTag, outcome.Created);
                span?.SetTag(BarakoTracing.CollectionSyncUpdatedTag, outcome.Updated);
                span?.SetTag(BarakoTracing.CollectionSyncUnchangedTag, outcome.Unchanged);
                span?.SetTag(BarakoTracing.CollectionSyncSkippedTag, outcome.Skipped);

                logger.LogInformation(
                    "Collection sync {Slug} for tenant {Tenant}: {Created} created, {Updated} updated, "
                  + "{Unchanged} unchanged, {Skipped} skipped",
                    sync.Slug, martenTenantId ?? "(default)",
                    outcome.Created, outcome.Updated, outcome.Unchanged, outcome.Skipped);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One sync that throws must not stop the others in the same tenant. The runner
                // already records an expected failure on the sync itself; reaching here means a
                // defect rather than a provider being down, so it is logged with the exception.
                logger.LogError(ex, "Collection sync {Slug} threw", sync.Slug);
                span?.SetTag(BarakoTracing.CollectionSyncOutcomeTag, "threw");
                span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);

                // Nothing of this sync's is left staged, or the next one's save would carry it.
                session.EjectAllPendingChanges();
                run++;
            }
        }

        return run;
    }
}
