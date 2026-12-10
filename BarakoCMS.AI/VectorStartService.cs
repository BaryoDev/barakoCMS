using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BarakoCMS.AI;

/// <summary>
/// Runs <see cref="VectorStartup"/> after the host has started, off the start path, and only when the module is
/// on. The host is serving before the first statement is sent, and a slow copy or index build delays nothing.
/// </summary>
internal sealed class VectorStartService(VectorStartup startup, IOptions<AiOptions> options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        // Hands the rest to the thread pool, so nothing before the first await holds up the host's start.
        await Task.Yield();
        try
        {
            await startup.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }
}
