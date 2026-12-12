using barakoCMS.Models;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// What the earlier link waits of a run say about a later one for the same entry and transition: it starts no
/// earlier than the latest of them ended, and only a link confirmed after the newest answer they took ends it.
/// </summary>
/// <remarks>
/// Read from the run's own stored attempts. Only attempts before the step count, so a retry of the step keeps
/// the bound it had. They are matched on what each resolved to, the key of the entry and the transition the type
/// declares, and not on how the step wrote its <c>Target</c>, so the same entry written two ways is one entry.
/// An earlier link wait that kept no key, which a wait that failed before it parked or an imported run has, is
/// taken to be for the same entry when it names the same transition, so it can only make the later wait stricter.
/// </remarks>
internal static class EarlierLinkWait
{
    /// <summary>The ended link waits before this step, when the step is a link wait. Empty otherwise.</summary>
    public static IReadOnlyList<WorkflowActionAttempt> Of(WorkflowRun run, WorkflowActionAttempt attempt) =>
        IsLinkWait(attempt)
            ? [.. run.Actions.Where(a => a.Ordinal < attempt.Ordinal && a.CompletedAt is not null && IsLinkWait(a))]
            : [];

    /// <summary>
    /// The bound a mark has to be at or after, which is the later of the run's start and the instant each matching
    /// earlier wait ended, and the floor it has to be strictly after, which is the newest answer one of them took, or null.
    /// </summary>
    public static (DateTimeOffset Bound, DateTimeOffset? Floor) For(
        IEnumerable<WorkflowActionAttempt> earlier, string key, string transition, DateTimeOffset started)
    {
        var bound = started;
        DateTimeOffset? floor = null;

        foreach (var a in earlier.Where(a => Concerns(a, key, transition)))
        {
            if (EndOf(a) is { } ended && ended > bound)
            {
                bound = ended;
            }

            if (a.Wait?.AnsweredAt is { } answered && (floor is null || answered > floor))
            {
                floor = answered;
            }
        }

        return (bound, floor);
    }

    /// <summary>
    /// The instant the earlier wait itself ended, met or timed out, which its wait records. Not the end of its step:
    /// an <c>OnTimeout</c> branch runs after the wait timed out and before the step ends, and a link it sends can be
    /// confirmed while it still runs. A wait that recorded no end, one that failed before it parked or an imported
    /// one, counts to the end of its step, which is later and so only stricter.
    /// </summary>
    private static DateTimeOffset? EndOf(WorkflowActionAttempt a) => a.Wait?.ResumedAt ?? a.CompletedAt;

    private static bool Concerns(WorkflowActionAttempt a, string key, string transition)
    {
        if (a.Wait is { Kind: ActionLinkWaitTrigger.KindName } wait && !string.IsNullOrEmpty(wait.Key) && !string.IsNullOrEmpty(wait.Expect))
        {
            return string.Equals(wait.Key, key, StringComparison.Ordinal)
                && string.Equals(wait.Expect, transition, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(Of(a, ActionLinkWaitTrigger.TransitionParameter), transition, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLinkWait(WorkflowActionAttempt a) =>
        string.Equals(a.ActionType, "Wait", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Of(a, "Until"), ActionLinkWaitTrigger.KindName, StringComparison.Ordinal);

    private static string Of(WorkflowActionAttempt a, string name) =>
        (a.Parameters?.GetValueOrDefault(name) ?? string.Empty).Trim();
}
