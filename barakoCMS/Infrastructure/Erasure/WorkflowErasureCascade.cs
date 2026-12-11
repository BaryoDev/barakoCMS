using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Erasure;

/// <summary>
/// Removes what workflows copied out of an erased entry: its outbox messages, the captured
/// outputs and error text on its runs, and the baseline of any run waiting on one of its fields.
/// </summary>
/// <remarks>
/// An outbox message body is the exact JSON that was or would be sent, so the row goes, and a
/// pending one cannot send afterwards. A run stays as history with its values blanked, and so do the
/// response bodies of its webhook deliveries. A baseline is a hash of the entry's data, so it goes from
/// the runs of the entry and from the runs of other entries that wait on one of its fields, whether
/// they are parked on it or resumed and waiting to be called again. Execution
/// logs and missed triggers hold only ids and event names and are left alone.
/// </remarks>
internal sealed class WorkflowErasureCascade : IContentErasureCascade
{
    public async Task QueueAsync(IDocumentSession session, Guid contentId, string contentType, CancellationToken ct)
    {
        session.DeleteWhere<OutboxMessage>(m => m.ContentId == contentId);

        var fieldKey = barakoCMS.Features.Workflows.EntryFieldWaitTrigger.KeyOf(contentId);

        // A run resumed and waiting to be called again has no parked key, and its wait still holds the
        // baseline until the step ends, which can be hours when a timeout branch keeps failing. So the
        // runs neither parked nor final are read as well and matched on the key of their waits.
        var candidates = await session.Query<WorkflowRun>()
            .Where(r => r.ContentId == contentId || r.ParkedKey == fieldKey
                || r.Status == RunStatus.Pending || r.Status == RunStatus.Running)
            .ToListAsync(ct);
        var runs = candidates
            .Where(r => r.ContentId == contentId || r.ParkedKey == fieldKey
                || r.Actions.Any(a => string.Equals(a.Wait?.Key, fieldKey, StringComparison.Ordinal)))
            .ToList();
        foreach (var run in runs)
        {
            foreach (var action in run.Actions)
            {
                if (action.Wait is { } wait)
                {
                    wait.Baseline = null;
                }

                if (run.ContentId != contentId)
                {
                    continue;
                }

                action.Outputs = null;
                action.Error = null;
                action.History = action.History.Select(h => h with { Error = null }).ToList();
                if (action.Compensation is { } undo)
                {
                    undo.Error = null;
                }
            }

            session.Store(run);
        }

        // A delivery keeps the first bytes of what the provider answered, which can echo the entry.
        // The row stays as the record of the attempt.
        var runIds = runs.Where(r => r.ContentId == contentId).Select(r => r.Id).ToList();
        if (runIds.Count > 0)
        {
            var deliveries = await session.Query<WebhookDelivery>()
                .Where(d => d.RunId != null && runIds.Contains(d.RunId.Value))
                .ToListAsync(ct);
            foreach (var delivery in deliveries.Where(d => d.ResponseBody is not null))
            {
                delivery.ResponseBody = null;
                session.Store(delivery);
            }
        }
    }
}
