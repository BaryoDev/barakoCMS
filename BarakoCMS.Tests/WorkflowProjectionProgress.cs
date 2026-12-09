using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Models;

namespace BarakoCMS.Tests;

// Negative workflow tests wait here, not on a fixed sleep (#1231): the workflow shard in
// mt_event_progression must reach the newest committed row in mt_events, read from the store's own database.
internal static class WorkflowProjectionProgress
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    // Marten names the shard after the projection's full type name, as in "...WorkflowProjection:All".
    private static readonly string ShardPrefix = typeof(barakoCMS.Features.Workflows.WorkflowProjection).FullName!;

    /// <summary>
    /// Returns once the workflow shard has processed every event that was committed when this was
    /// called, and throws after <paramref name="timeout"/> if it never does. A run the projection
    /// queues is saved before the shard's progress moves, so after this returns every run those
    /// events cause is stored.
    /// </summary>
    public static async Task WaitAsync(IServiceProvider services, TimeSpan? timeout = null)
    {
        var store = services.GetRequiredService<IDocumentStore>();
        var limit = timeout ?? DefaultTimeout;
        var ct = TestContext.Current.CancellationToken;

        var target = await NewestEventAsync(store, ct);
        if (target == 0)
        {
            return;
        }

        var deadline = DateTime.UtcNow + limit;
        long? reached = null;

        while (true)
        {
            var progress = await store.Advanced.AllProjectionProgress(token: ct);
            reached = progress
                .Where(p => p.ShardName.StartsWith(ShardPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(p => (long?)p.Sequence)
                .Max();

            if (reached >= target)
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Timed out after {limit.TotalSeconds:0}s: the {ShardPrefix} shard "
                  + (reached is null ? "has no progress row" : $"reached event {reached}")
                  + $" and the newest committed event is {target}. A shard that stopped would let every "
                  + "assertion that a workflow did not fire pass.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
    }

    /// <summary>
    /// <see cref="WaitAsync"/>, then waits for every run of a workflow that creates a
    /// <paramref name="probeContentType"/> item to leave Pending and Running, so a count of the
    /// probes is the final count.
    /// </summary>
    public static async Task WaitForProbeRunsAsync(
        IServiceProvider services, string probeContentType, TimeSpan? timeout = null)
    {
        await WaitAsync(services, timeout);

        var limit = timeout ?? DefaultTimeout;
        var ct = TestContext.Current.CancellationToken;
        var deadline = DateTime.UtcNow + limit;

        using var scope = services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();

        var workflows = (await session.Query<WorkflowDefinition>().ToListAsync(ct))
            .Where(w => w.Actions.Any(a =>
                a.Parameters.TryGetValue("ContentType", out var type) && type == probeContentType))
            .Select(w => w.Id)
            .ToList();

        if (workflows.Count == 0)
        {
            return;
        }

        while (true)
        {
            var open = await session.Query<WorkflowRun>()
                .Where(r => workflows.Contains(r.WorkflowDefinitionId)
                    && (r.Status == RunStatus.Pending || r.Status == RunStatus.Running))
                .CountAsync(ct);

            if (open == 0)
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Timed out after {limit.TotalSeconds:0}s: {open} run(s) of the workflow that creates "
                  + $"'{probeContentType}' items never finished, so a count of them is not final.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
    }

    /// <summary>The runs stored for an entry, in any status.</summary>
    public static async Task<int> RunsForContentAsync(IServiceProvider services, Guid contentId)
    {
        using var scope = services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();

        return await session.Query<WorkflowRun>().CountAsync(r => r.ContentId == contentId);
    }

    /// <summary>The runs stored for a workflow, in any status.</summary>
    public static async Task<int> RunsForWorkflowAsync(IServiceProvider services, Guid workflowId)
    {
        using var scope = services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();

        return await session.Query<WorkflowRun>().CountAsync(r => r.WorkflowDefinitionId == workflowId);
    }

    private static async Task<long> NewestEventAsync(IDocumentStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var schema = store.Options.Events.DatabaseSchemaName;
        var rows = await session.QueryAsync<long>($"select coalesce(max(seq_id), 0) from {schema}.mt_events", ct);

        return rows.SingleOrDefault();
    }
}
