using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// Resumes parked runs, for a signal and for the check made once a park is stored. The deadline is
/// resumed by the runner's claim, which is the same write.
/// </summary>
/// <remarks>
/// <para>
/// Every resume is one write of the run, loaded and saved with its version, so it is the claim. The
/// runner's claim of an attempt (<c>WorkflowRunner.TryClaimAsync</c>) works the same way, and
/// <c>WorkflowRun</c> has optimistic concurrency for it. A condition, a deadline and another node can
/// all try at once: one save lands, the others are refused, load the run again, find the attempt no
/// longer parked and leave it. A resume that wins puts the attempt back to Pending, and the runner
/// claims it like any other.
/// </para>
/// <para>
/// A run is found by the key it is parked on, which is indexed, so a signal reads only the runs that
/// wait on that key.
/// </para>
/// </remarks>
internal sealed class WorkflowWaits(IDocumentStore store, IDocumentSession scope, IServiceProvider services, ILogger<WorkflowWaits> logger)
    : IWorkflowWaits
{
    private const int Tries = 3;

    /// <summary>The runs read for one signal in one query.</summary>
    private const int PageSize = 500;

    public async Task<int> SignalAsync(string kind, string key, string? value, DateTimeOffset? occurredAt, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(key)) return 0;

        var trigger = services.GetServices<IWorkflowWaitTrigger>()
            .FirstOrDefault(t => string.Equals(t.Kind, kind, StringComparison.Ordinal));

        // Every run parked on the key, a page at a time, before any is resumed so the pages do not
        // shift under the read. None is dropped: a key with more waiting runs than a page is read to its end.
        var ids = new List<Guid>();
        await using (var read = store.QuerySession(scope.TenantId))
        {
            for (var page = 0; ; page++)
            {
                var batch = await read.Query<WorkflowRun>()
                    .Where(r => r.ParkedKey == key)
                    .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
                    .Skip(page * PageSize).Take(PageSize)
                    .Select(r => r.Id)
                    .ToListAsync(ct);

                ids.AddRange(batch);
                if (batch.Count < PageSize) break;
            }
        }

        var resumed = 0;

        foreach (var id in ids)
        {
            if (await ResumeAsync(id, WorkflowResume.ConditionMet, wait => Matches(wait, kind, key), ct, (wait, token) => Accepts(trigger, wait, value, occurredAt, token)))
            {
                resumed++;
            }
        }

        if (resumed > 0)
        {
            logger.LogDebug("A signal on {Kind} resumed {Count} parked run(s)", barakoCMS.Infrastructure.Logging.LogSafe.Value(kind), resumed);
        }

        return resumed;
    }

    private static bool Matches(WorkflowWait wait, string kind, string key) =>
        wait.ResumedBy is null
        && string.Equals(wait.Kind, kind, StringComparison.Ordinal)
        && string.Equals(wait.Key, key, StringComparison.Ordinal);

    /// <summary>
    /// A trigger that reads the truth settles it: the run resumes when the condition holds now. Any
    /// other is trusted on the value and the time of the signal.
    /// </summary>
    private static async Task<bool> Accepts(IWorkflowWaitTrigger? trigger, WorkflowWait wait, string? value, DateTimeOffset? occurredAt, CancellationToken ct)
    {
        if (trigger is { ChecksCurrentState: true }) return await trigger.IsMetAsync(wait, ct);

        return (wait.Expect is null || string.Equals(wait.Expect, value, StringComparison.OrdinalIgnoreCase))
            && (occurredAt is not { } at || wait.ParkedAt is not { } parked || at >= parked);
    }

    /// <summary>
    /// Resumes the parked attempt of one run when <paramref name="accepts"/> says its wait is the one.
    /// </summary>
    /// <returns>True only for the call whose write landed.</returns>
    internal async Task<bool> ResumeAsync(
        Guid runId, WorkflowResume why, Func<WorkflowWait, bool> accepts, CancellationToken ct,
        Func<WorkflowWait, CancellationToken, Task<bool>>? confirm = null)
    {
        for (var tries = 0; tries < Tries; tries++)
        {
            await using var session = store.LightweightSession(scope.TenantId);

            var run = await session.LoadAsync<WorkflowRun>(runId, ct);
            var attempt = run?.Actions.FirstOrDefault(a => a.Status == AttemptStatus.Parked);

            if (run is null || attempt?.Wait is not { } wait || !accepts(wait)) return false;
            if (confirm is not null && !await confirm(wait, ct)) return false;
            if (!run.Resume(attempt, why, DateTimeOffset.UtcNow)) return false;

            session.Update(run);

            try
            {
                await session.SaveChangesAsync(ct);
                return true;
            }
            catch (Exception ex) when (ConcurrencyConflict.Is(ex))
            {
                // Another resumer, a cancel or the runner wrote the run first. Read it again: if the
                // attempt is no longer parked there is nothing left to do.
            }
        }

        return false;
    }

    /// <summary>
    /// Asks the trigger whether the wait a run has just parked on is already met, and resumes the run
    /// when it is. Closes the gap between the trigger's first check and the park being stored.
    /// </summary>
    /// <returns>True when this call resumed the run.</returns>
    internal async Task<bool> ResumeIfMetAsync(Guid runId, CancellationToken ct)
    {
        WorkflowWait? wait;

        await using (var read = store.QuerySession(scope.TenantId))
        {
            var run = await read.LoadAsync<WorkflowRun>(runId, ct);
            wait = run?.Actions.FirstOrDefault(a => a.Status == AttemptStatus.Parked)?.Wait;
        }

        if (wait is null || wait.ResumedBy is not null) return false;

        var trigger = services.GetServices<IWorkflowWaitTrigger>()
            .FirstOrDefault(t => string.Equals(t.Kind, wait.Kind, StringComparison.Ordinal));
        if (trigger is null || !await trigger.IsMetAsync(wait, ct)) return false;

        return await ResumeAsync(runId, WorkflowResume.ConditionMet, w => w.ResumedBy is null && w.Key == wait.Key && w.Kind == wait.Kind, ct);
    }
}
