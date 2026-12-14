using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// The events a case can raise besides a save: a transition of an entry the case gives, and a sweep of the schedule
/// workflows as of one moment. Each acts in the session of the scratch scope and names the scratch tenant and no other.
/// </summary>
/// <remarks>
/// The run queue is the scratch scope's own, so a transition queues the runs of the scratch tenant's workflows and a sweep
/// reads the scratch tenant's workflows and entries. Nothing here lists tenants: the sweep a real server runs picks its
/// tenants from <c>TenantPartitions</c>, and this one is handed one session. The moment a case names is an argument of the
/// sweep and nothing else, so no clock of the server changes.
/// </remarks>
internal static class ConfigTestEvents
{
    /// <summary>The name a transition of a case is recorded under in the scratch tenant's audit log.</summary>
    public const string ActorName = "config-test";

    /// <summary>
    /// Makes the transition <c>when.transition</c> on the entry <c>when.entry</c>, as the system and with the permission
    /// checks skipped, then queues the workflows that transition fires. The failure that says why nothing was done, or null.
    /// </summary>
    public static async Task<CaseFailure?> TransitionAsync(
        ScratchScope scope, TestCaseWhen when, IReadOnlyDictionary<string, Guid> ids, CancellationToken ct)
    {
        ConfigTestEntries.RequireScratch(scope);
        if (when.Entry is not { } name || !ids.TryGetValue(name, out var id))
        {
            return new CaseFailure("when.entry", "an entry the case gives", "no such entry was saved");
        }

        var session = scope.Services.GetRequiredService<IDocumentSession>();
        if (await session.LoadAsync<barakoCMS.Models.Content>(id, ct) is not { } content)
        {
            return new CaseFailure("when.entry", "an entry the case gives", "the entry is not there");
        }

        var seen = (await session.Events.FetchStreamAsync(id, token: ct)).Select(e => e.Sequence).DefaultIfEmpty(0).Max();
        var result = await scope.Services.GetRequiredService<IContentTransitioner>().TransitionAsync(
            content, when.Transition ?? string.Empty, ContentTransitionActor.ForSystem(ActorName),
            new ContentTransitionOptions { SkipPermissionChecks = true, Data = ConfigTestEntries.Normalised(when.Data) }, ct);
        if (!result.Succeeded)
        {
            var why = string.Join(" ", result.Errors.Take(5).Select(e => ConfigTestText.Clean(e, 200)));
            return new CaseFailure("when", "the transition made", $"it was refused ({result.Outcome}): {why}");
        }

        var made = (await session.Events.FetchStreamAsync(id, token: ct)).Where(e => e.Sequence > seen).ToList();
        var moved = await ConfigTestEntries.ReadFreshAsync(scope, id, ct);
        if (moved is null || !made.Any(e => e.Data is barakoCMS.Events.ContentTransitioned))
        {
            return new CaseFailure("when", "the transition recorded", "the entry has no event the workflows could be queued for");
        }

        // As the server's projection does: the values a transition sends are an update of their own, and the move is not one.
        var queue = scope.Services.GetRequiredService<IWorkflowRunQueue>();
        foreach (var update in made.Where(e => e.Data is barakoCMS.Events.ContentUpdated))
        {
            await queue.EnqueueAsync(moved, WorkflowEvents.Updated, update.Sequence, ct);
        }

        await queue.EnqueueAsync(
            moved, WorkflowEvents.ForTransition(result.Transition ?? when.Transition!), made.Last(e => e.Data is barakoCMS.Events.ContentTransitioned).Sequence, ct);
        return null;
    }

    /// <summary>
    /// Queues the runs of the schedule workflows of the scratch tenant that are due at <c>when.now</c>, through the sweep
    /// the server runs, handed the scratch tenant's session and queue.
    /// </summary>
    public static async Task<CaseFailure?> ScheduleAsync(ScratchScope scope, TestCaseWhen when, IConfiguration configuration, CancellationToken ct)
    {
        ConfigTestEntries.RequireScratch(scope);
        if (!TestCaseRules.TryParseNow(when.Now, out var now))
        {
            return new CaseFailure("when.now", "a date and time from 2000 to 2100", ConfigTestText.Clean(when.Now, 60) ?? "none given");
        }

        await ScheduleSweep.RunAsync(
            scope.Services.GetRequiredService<IDocumentSession>(), scope.Services.GetRequiredService<IWorkflowRunQueue>(), now, ct, configuration);
        return null;
    }
}
