using Marten;

namespace barakoCMS.Infrastructure.Partitioning;

/// <summary>
/// Keeps day partitions ahead of the clock for the webhook delivery table, when
/// <see cref="WebhookDeliveryPartitioning.EnabledKey"/> is on. Does nothing, and costs nothing, when it is off.
/// </summary>
/// <remarks>
/// A row for a day with no partition still lands in the DEFAULT partition and is still read, so a
/// stopped host loses nothing. Making the partitions is idempotent and safe from two nodes at once.
/// </remarks>
internal sealed class WebhookDeliveryPartitionService(
    IDocumentStore store,
    IConfiguration configuration,
    ILogger<WebhookDeliveryPartitionService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!WebhookDeliveryPartitioning.IsEnabled(configuration))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await WebhookDeliveryPartitioning.MaintainAsync(store, DateTimeOffset.UtcNow, logger, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Making the webhook delivery day partitions failed; the next pass tries again");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
