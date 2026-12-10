using barakoCMS.Models;

namespace barakoCMS.Features.Workflows.Decisions;

/// <summary>Where a decision stands, read from its run.</summary>
internal enum Standing
{
    /// <summary>The wait is open and its deadline has not passed.</summary>
    Open,

    /// <summary>The step is queued or running and has not parked on the task yet.</summary>
    NotReady,

    /// <summary>The run was cancelled.</summary>
    Stopped,

    /// <summary>The deadline passed, whether or not the runner has claimed it yet.</summary>
    TimedOut,

    /// <summary>Somebody answered.</summary>
    Answered,

    /// <summary>The same user answered with the same option already.</summary>
    Repeat,

    /// <summary>The step finished or failed in a way that takes no answer.</summary>
    Closed,
}

internal static class DecisionStanding
{
    /// <summary>
    /// The standing of the decision the attempt holds. <paramref name="option"/> and
    /// <paramref name="caller"/> tell a repeat of an answer from another one.
    /// </summary>
    public static Standing Of(WorkflowRun run, WorkflowActionAttempt attempt, string? option, Guid caller)
    {
        if (run.CancelledAt is not null) return Standing.Stopped;

        if (attempt.Wait is not { } wait)
        {
            return attempt.Status is AttemptStatus.Pending or AttemptStatus.Running ? Standing.NotReady : Standing.Closed;
        }

        if (wait.ResumedBy == WorkflowResume.ConditionMet)
        {
            var received = wait.Received;
            return option is not null
                   && string.Equals(received?.GetValueOrDefault(DecisionTasks.OptionKey), option, StringComparison.Ordinal)
                   && string.Equals(received?.GetValueOrDefault(DecisionTasks.ByKey), caller.ToString(), StringComparison.Ordinal)
                ? Standing.Repeat
                : Standing.Answered;
        }

        if (wait.ResumedBy == WorkflowResume.TimedOut) return Standing.TimedOut;
        if (attempt.Status != AttemptStatus.Parked) return Standing.Closed;

        return wait.Deadline <= DateTimeOffset.UtcNow ? Standing.TimedOut : Standing.Open;
    }
}
