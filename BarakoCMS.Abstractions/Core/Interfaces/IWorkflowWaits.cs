namespace barakoCMS.Core.Interfaces;

/// <summary>
/// Tells parked workflow runs that what they wait for happened. A module that registers a wait
/// trigger calls it from wherever its thing is observed.
/// </summary>
/// <remarks>
/// Scoped to a tenant, like the session it writes through. Parked runs are found by kind and key
/// without reading the others, and each is resumed through one claim: if the step's deadline or
/// another caller resumes it first, this call leaves it alone and does not count it.
///
/// For a trigger whose <see cref="barakoCMS.Features.Workflows.IWorkflowWaitTrigger.ChecksCurrentState"/>
/// is true the work of one call is bounded: the condition is asked once per expected value, a first
/// page of runs is resumed here, and the rest are handed to the workflow runner, which asks the
/// trigger again for each. A trigger trusted on the value is resumed in full by this call, a page at
/// a time, since nothing can ask it later. A run that fails is logged and does not stop the others.
/// </remarks>
public interface IWorkflowWaits
{
    /// <summary>
    /// Resumes the runs of this tenant parked on <paramref name="kind"/> and <paramref name="key"/>
    /// whose wait expects <paramref name="value"/>, or any value when the wait names none.
    /// </summary>
    /// <param name="kind">The trigger's <see cref="barakoCMS.Features.Workflows.IWorkflowWaitTrigger.Kind"/>.</param>
    /// <param name="key">What the waits watch, as their <see cref="Models.WorkflowWait.Key"/>.</param>
    /// <param name="value">What happened, compared ignoring case with the wait's expected value, or null.</param>
    /// <param name="occurredAt">
    /// When it happened, or null when that is now. A wait that began after this moment is left alone,
    /// so an observer that reads events late does not resume a wait with something that happened
    /// before the wait began.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many runs this call resumed. Runs it handed to the runner are not counted.</returns>
    Task<int> SignalAsync(string kind, string key, string? value, DateTimeOffset? occurredAt, CancellationToken ct);
}
