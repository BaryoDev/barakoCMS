using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>Runs the workflow runner until it has nothing due, the way WorkflowRunTests does.</summary>
internal static class RunnerDrain
{
    public static async Task DrainAsync(IServiceProvider services, CancellationToken ct)
    {
        var runner = new WorkflowRunner(
            services,
            services.GetRequiredService<ILogger<WorkflowRunner>>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<barakoCMS.Features.Workflows.WorkflowMetrics>());

        var polls = 0;
        while (await runner.RunOnceAsync(ct))
        {
            if (++polls > 200) throw new InvalidOperationException("The runner never went idle.");
        }
    }

    /// <summary>
    /// Stores the entry, queues the runs one event on it starts and runs them to the end, with the
    /// fixture's hosted runner stopped so it cannot take them first. Returns how many were queued.
    /// </summary>
    public static async Task<int> RunEventAsync(
        IntegrationTestFixture fixture, Content entry, string eventType, CancellationToken ct)
    {
        var queued = 0;

        await fixture.WithWorkflowRunnersPausedAsync(async () =>
        {
            using (var scope = fixture.Services.CreateScope())
            {
                var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
                session.Store(entry);
                await session.SaveChangesAsync(ct);

                var queue = scope.ServiceProvider.GetRequiredService<IWorkflowRunQueue>();
                queued = await queue.EnqueueAsync(entry, eventType, Random.Shared.NextInt64(1, long.MaxValue), ct);
            }

            await DrainAsync(fixture.Services, ct);
        }, ct);

        return queued;
    }
}
