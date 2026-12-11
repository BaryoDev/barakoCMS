using barakoCMS.Infrastructure.Partitioning;
using barakoCMS.Infrastructure.Retention;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.WebhookDeliveries;

/// <summary>
/// Removes webhook delivery rows older than <c>Webhooks:DeliveryLogRetentionDays</c>, and separately
/// clears <see cref="WebhookDelivery.ResponseBody"/> on rows older than
/// <c>Webhooks:ResponseBodyRetentionHours</c>.
/// </summary>
/// <remarks>
/// Same shape as <c>TokenCleanupService</c>: an hourly tick, a short delay after start, one
/// <c>DeleteWhere</c> (or update) per pass, and nothing thrown out of the loop. The one difference
/// is that a delivery is a tenant's document, so the pass visits every partition holding one rather
/// than the default partition a plain scope lands on.
///
/// The two windows are independent and deliberately far apart, the way
/// <c>WorkflowRunRetentionService</c> runs two windows in one service rather than two competing
/// background services. The row is worth keeping for months: "did this workflow's hook fire, and
/// when" is a question worth answering long after the fact. The response body is worth keeping for
/// hours: debugging a webhook a provider is rejecting happens in the same shift it broke in, and the
/// body can hold a credential the provider echoed back (see <c>Models/WebhookDelivery.cs</c>), so
/// the shorter window is also the one a credential should not survive. See issue #607.
///
/// Zero or less keeps a window forever, the reading <c>WorkflowRunRetentionService</c> settled on
/// for the same reason: "0" also reads as "delete immediately", and keeping is the direction a
/// mistake can be recovered from. Each window uses that reading on its own; a deployment can keep
/// the row forever while still clearing bodies hourly, or the other way round.
/// </remarks>
internal sealed class WebhookDeliveryRetentionService(
    IDocumentStore store,
    IConfiguration config,
    ILogger<WebhookDeliveryRetentionService> logger) : BackgroundService
{
    public const string RetentionDaysKey = "Webhooks:DeliveryLogRetentionDays";
    public const int DefaultRetentionDays = 30;

    public const string ResponseBodyRetentionHoursKey = "Webhooks:ResponseBodyRetentionHours";

    /// <summary>
    /// A day. The debugging value of a response body is measured in hours, not the months the row
    /// itself is worth keeping for, and a day covers a shift plus a weekend on-call reading it the
    /// next business morning without leaving a credential sitting in the log any longer than that.
    /// </summary>
    public const int DefaultResponseBodyRetentionHours = 24;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    public int RetentionDays => config.GetValue(RetentionDaysKey, DefaultRetentionDays);

    public int ResponseBodyRetentionHours => config.GetValue(ResponseBodyRetentionHoursKey, DefaultResponseBodyRetentionHours);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (RetentionDays <= 0 && ResponseBodyRetentionHours <= 0)
        {
            logger.LogInformation(
                "{RowKey} and {BodyKey} are both zero or less, so webhook deliveries and their response bodies are kept forever.",
                RetentionDaysKey, ResponseBodyRetentionHoursKey);
            return;
        }

        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (removed, bodiesCleared) = await SweepAllTenantsAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (removed > 0)
                {
                    logger.LogInformation("Webhook delivery retention removed {Count} row(s)", removed);
                }
                if (bodiesCleared > 0)
                {
                    logger.LogInformation("Webhook delivery retention cleared {Count} response body/bodies", bodiesCleared);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error during the webhook delivery retention sweep");
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Held while one node sweeps, so two nodes do not clear and delete the same rows.</summary>
    private const long SweepLockKey = 8_242_026_004L;

    public async Task<(int RowsRemoved, int BodiesCleared)> SweepAllTenantsAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        var bodiesCleared = 0;

        // Bodies are cleared first. A row due for outright deletion this pass has nothing left
        // to clear either way, and clearing before deleting means a row that is due for deletion
        // next sweep instead of this one never sits with an expired body in the meantime.
        var result = await RetentionSweeper.TrySweepAllTenantsAsync(
            store, config, SweepLockKey, PartitionsWithDeliveriesSql,
            Declarations(RetentionDays, WebhookDeliveryPartitioning.IsEnabled(config)),
            nowUtc, logger, "Webhook delivery", ct,
            beforeDeletes: async (session, token) =>
            {
                var cleared = await ClearExpiredResponseBodiesAsync(session, nowUtc, ResponseBodyRetentionHours, token);
                bodiesCleared += cleared;
                return 0;
            });

        return (result.Removed, bodiesCleared);
    }

    /// <summary>
    /// The one declaration. With <paramref name="partitioned"/> false it is the plain row delete. With
    /// it true the declaration also drops whole day partitions that are past retention.
    /// </summary>
    internal static IReadOnlyList<RetentionDeclaration> Declarations(int days, bool partitioned = false)
    {
        // One window for every tenant, so the tenants read before the detach cannot change by the drop.
        // If windows ever differ per tenant, the tenants have to be read again under the lock.
        var rows = new RetentionDeclaration<WebhookDelivery>(
            "Webhook deliveries",
            cutoff => d => d.CreatedAt < cutoff,
            _ => days <= 0 ? null : TimeSpan.FromDays(days));

        return partitioned ? [new PartitionedRetentionDeclaration<WebhookDelivery>(rows, Table, new PartitionDropper(Table))] : [rows];
    }

    private static readonly PartitionedTable Table = new(
        WebhookDeliveryPartitioning.Schema, WebhookDeliveryPartitioning.TableName, "created_at");

    private const string PartitionsWithDeliveriesSql =
        "select distinct tenant_id from public.mt_doc_webhook_deliveries";

    /// <summary>
    /// Deletes the rows older than the window in one partition. Pure over the session, so a test
    /// drives it without the timer.
    /// </summary>
    /// <returns>How many rows were removed.</returns>
    public static Task<int> SweepTenantAsync(
        IDocumentSession session, DateTimeOffset nowUtc, int days, CancellationToken ct) =>
        RetentionSweeper.SweepSessionAsync(session, session.TenantId, Declarations(days), nowUtc, ct);

    /// <summary>Rows per batch, and batches per pass, matching <c>WorkflowRunRetentionService</c>.</summary>
    private const int BodyClearBatchSize = 500;
    private const int MaxBodyClearBatchesPerSweep = 20;

    /// <summary>
    /// Clears <see cref="WebhookDelivery.ResponseBody"/> on rows older than the window in one
    /// partition and stamps <see cref="WebhookDelivery.ResponseBodyClearedAt"/>, leaving every other
    /// field on the row untouched. Pure over the session, so a test drives it without the timer.
    /// </summary>
    /// <remarks>
    /// Filtered on <c>ResponseBody != null</c> so a row already cleared, or one that never had a
    /// body to begin with, is not rewritten on every later pass: once <see cref="WebhookDelivery.ResponseBodyClearedAt"/>
    /// is set it stays set, which is what lets a cleared body be told apart from one that was empty
    /// from the start.
    /// </remarks>
    /// <returns>How many rows had their response body cleared.</returns>
    public static async Task<int> ClearExpiredResponseBodiesAsync(
        IDocumentSession session, DateTimeOffset nowUtc, int hours, CancellationToken ct)
    {
        if (hours <= 0) return 0;

        var cutoff = nowUtc.AddHours(-hours);
        var cleared = 0;

        for (var batch = 0; batch < MaxBodyClearBatchesPerSweep; batch++)
        {
            var due = await session.Query<WebhookDelivery>()
                .Where(d => d.ResponseBody != null && d.CreatedAt < cutoff)
                .OrderBy(d => d.CreatedAt)
                .Take(BodyClearBatchSize)
                .ToListAsync(ct);

            if (due.Count == 0) break;

            foreach (var delivery in due)
            {
                delivery.ResponseBody = null;
                delivery.ResponseBodyClearedAt = nowUtc;
                session.Store(delivery);
            }

            await session.SaveChangesAsync(ct);
            cleared += due.Count;

            if (due.Count < BodyClearBatchSize) break;
        }

        return cleared;
    }
}
