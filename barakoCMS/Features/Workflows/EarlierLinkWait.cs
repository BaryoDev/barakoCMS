using barakoCMS.Models;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// Finds when the latest earlier link wait of a run, for the same transition and entry as a step, ended.
/// </summary>
/// <remarks>
/// Read from the run's own stored attempts, so it does not depend on the clock of the node that runs the
/// step. Only attempts before the step count, so a retry of the step keeps the bound it had.
/// </remarks>
internal static class EarlierLinkWait
{
    public static DateTimeOffset? EndedAt(WorkflowRun run, WorkflowActionAttempt attempt)
    {
        if (!IsLinkWait(attempt))
        {
            return null;
        }

        return run.Actions
            .Where(a => a.Ordinal < attempt.Ordinal && a.CompletedAt is not null && IsLinkWait(a) && SameThing(a, attempt))
            .Select(a => a.CompletedAt)
            .Max();
    }

    private static bool IsLinkWait(WorkflowActionAttempt a) =>
        string.Equals(a.ActionType, "Wait", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Of(a, "Until"), ActionLinkWaitTrigger.KindName, StringComparison.Ordinal);

    private static bool SameThing(WorkflowActionAttempt a, WorkflowActionAttempt b) =>
        string.Equals(Of(a, ActionLinkWaitTrigger.TransitionParameter), Of(b, ActionLinkWaitTrigger.TransitionParameter), StringComparison.OrdinalIgnoreCase)
        && string.Equals(Of(a, "Target"), Of(b, "Target"), StringComparison.Ordinal)
        && string.Equals(Of(a, "ContentType"), Of(b, "ContentType"), StringComparison.OrdinalIgnoreCase);

    private static string Of(WorkflowActionAttempt a, string name) =>
        (a.Parameters?.GetValueOrDefault(name) ?? string.Empty).Trim();
}
