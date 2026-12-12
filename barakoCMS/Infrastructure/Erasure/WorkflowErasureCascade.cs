using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;

namespace barakoCMS.Infrastructure.Erasure;

/// <summary>
/// Removes what workflows copied out of an erased entry: its outbox messages, the captured
/// outputs and error text on its runs, the baseline of any run waiting on one of its fields or for one
/// of its links, and the marks of its confirmed links.
/// </summary>
/// <remarks>
/// An outbox message body is the exact JSON that was or would be sent, so the row goes, and a
/// pending one cannot send afterwards. A run stays as history with its values blanked, and so do the
/// response bodies of its webhook deliveries. A baseline is a hash of the entry's data or, for a link, the
/// start of a run, so it goes from the runs of the entry and from the runs of other entries that wait on
/// one of its fields or links, whether they are parked on it or resumed and waiting to be called again.
/// The time a link wait on the entry took its answer goes with them; a wait on another entry keeps its own.
/// A run keeps the key of its wait, as it does for a field, and a wait on an erased entry is never met. Execution
/// logs and missed triggers hold only ids and event names and are left alone.
/// </remarks>
internal sealed class WorkflowErasureCascade : IContentErasureCascade
{
    private const int Page = barakoCMS.Features.Workflows.WorkflowWaitLimits.MaxSignalFanOut;

    // Any step of the run holds a wait on the key. Status and ParkedKey are indexed; this is not, and
    // runs only on the open runs the status index finds.
    private const string WaitsOnSql = "d.data -> 'Actions' @> ?::jsonb";

    public async Task QueueAsync(IDocumentSession session, Guid contentId, string contentType, CancellationToken ct)
    {
        session.DeleteWhere<OutboxMessage>(m => m.ContentId == contentId);

        // A confirmed link's mark names the entry. The link cannot be used once the entry is gone, so the
        // mark's work as a replay guard is over.
        session.DeleteWhere<ActionLinkUse>(u => u.ContentId == contentId);

        var linkKey = barakoCMS.Features.Workflows.ActionLinkWaitTrigger.KeyOf(contentId);
        var runs = await RunsOfAsync(session, contentId, ct);
        foreach (var run in runs)
        {
            foreach (var action in run.Actions)
            {
                if (action.Wait is { } wait)
                {
                    wait.Baseline = null;

                    // The time a link for the erased entry was confirmed goes with the start. A wait on another
                    // entry keeps its own: it is the floor a later wait on that entry needs, and without it that
                    // wait could take the same answer again.
                    if (string.Equals(wait.Key, linkKey, StringComparison.Ordinal))
                    {
                        wait.AnsweredAt = null;
                    }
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

    /// <summary>
    /// The runs of the entry, and the runs that hold a wait on one of its fields, whether parked on it or
    /// resumed and waiting to be called again.
    /// </summary>
    private static async Task<List<WorkflowRun>> RunsOfAsync(IDocumentSession session, Guid contentId, CancellationToken ct)
    {
        var fieldKey = barakoCMS.Features.Workflows.EntryFieldWaitTrigger.KeyOf(contentId);
        var linkKey = barakoCMS.Features.Workflows.ActionLinkWaitTrigger.KeyOf(contentId);
        var waitsOnField = JsonSerializer.Serialize(new[] { new { Wait = new { Key = fieldKey } } });
        var waitsOnLink = JsonSerializer.Serialize(new[] { new { Wait = new { Key = linkKey } } });

        // A run resumed and waiting to be called again has no parked key, and its wait still holds the
        // baseline until the step ends, which can be hours when a timeout branch keeps failing. So a run
        // neither parked nor final is matched in SQL on the key of its waits: the status index finds the
        // open runs and the containment keeps the ones on this entry, so the others are never loaded.
        // Read a page at a time, in id order.
        var runs = new List<WorkflowRun>();
        var after = Guid.Empty;
        while (true)
        {
            var page = await session.Query<WorkflowRun>()
                .Where(r => r.ContentId == contentId || r.ParkedKey == fieldKey || r.ParkedKey == linkKey
                    || ((r.Status == RunStatus.Pending || r.Status == RunStatus.Running)
                        && (r.MatchesSql(WaitsOnSql, waitsOnField) || r.MatchesSql(WaitsOnSql, waitsOnLink))))
                .Where(r => r.MatchesSql("d.id > ?", after))
                .OrderBy(r => r.Id)
                .Take(Page)
                .ToListAsync(ct);
            runs.AddRange(page);
            if (page.Count < Page)
            {
                break;
            }

            after = page[^1].Id;
        }

        return runs;
    }
}
