namespace barakoCMS.Features.Workflows;

/// <summary>
/// Something a <c>Wait</c> step can wait for. Implement it to add a trigger without a change to core,
/// and register it from <see cref="Modules.IBarakoModule.ConfigureWorkflowWaits"/>.
/// </summary>
/// <remarks>
/// <para>
/// A <c>Wait</c> step names its trigger in <c>Until</c>. The first time the step runs, the trigger
/// is asked what to watch (<see cref="OpenAsync"/>) and whether it already happened
/// (<see cref="IsMetAsync"/>). If not, the run is parked with that target and holds no lease. A
/// parked run is resumed by <see cref="Core.Interfaces.IWorkflowWaits.SignalAsync"/>, which the
/// module calls when its thing happens, or by the step's deadline, whichever comes first. Both go
/// through one claim, so the step resumes once.
/// </para>
/// <para>
/// A trigger is built per tenant scope, so it may take an <c>IDocumentSession</c> and reads that
/// tenant.
/// </para>
/// </remarks>
public interface IWorkflowWaitTrigger
{
    /// <summary>
    /// The name a workflow writes in <c>Until</c>. Core's own is a single capitalised word, a
    /// module's starts with the module name and a dot.
    /// </summary>
    string Kind { get; }

    /// <summary>
    /// The refusals for a <c>Wait</c> step's parameters, checked when a workflow is saved. Empty when
    /// they are fine. The default accepts everything.
    /// </summary>
    /// <param name="parameters">The step's parameters as written, placeholders unresolved.</param>
    IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> parameters) => [];

    /// <summary>
    /// Reads the step's resolved parameters and says what to watch.
    /// </summary>
    /// <param name="context">The step's context: its parameters with placeholders resolved, and the entry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The target, or <see cref="WorkflowWaitTarget.Refused"/> with why the step cannot wait.</returns>
    Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct);

    /// <summary>
    /// Whether what the step waits for has already happened. Asked before the run is parked, and once
    /// more after the park is stored, so a signal that came in between is not lost.
    /// </summary>
    /// <remarks>
    /// The default says no, which leaves the run to a signal or the deadline. A trigger that can read
    /// the truth cheaply should answer it.
    /// </remarks>
    /// <param name="wait">The wait as it would be, or is, stored.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> IsMetAsync(Models.WorkflowWait wait, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// True when <see cref="IsMetAsync"/> reads the truth as it is now, so a signal only has to say
    /// "look again" and the answer settles it.
    /// </summary>
    /// <remarks>
    /// A signal for such a trigger resumes the run when <see cref="IsMetAsync"/> says yes, whatever the
    /// signal's value or time. One signal asks it once per expected value and baseline, so the answer has to
    /// depend on the wait's kind, key, expected value and <see cref="Models.WorkflowWait.Baseline"/> only. That does not depend on a clock the signal and the runner share, and a
    /// signal that is replayed or late is harmless. A trigger that leaves this false is trusted on the
    /// signal's kind, key and value, and a signal older than the wait is ignored. The deadline asks
    /// <see cref="IsMetAsync"/> too, whatever this says, so a signal that never arrived still ends a
    /// wait that was met.
    /// </remarks>
    bool ChecksCurrentState => false;
}

/// <summary>What a trigger says a <c>Wait</c> step should watch.</summary>
public sealed record WorkflowWaitTarget
{
    /// <summary>The thing watched, as signals name it. Empty on a refusal.</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>The value a signal has to carry, or null for any. See <see cref="Models.WorkflowWait.Expect"/>.</summary>
    public string? Expect { get; init; }

    /// <summary>What the run waits for, in a sentence. No personal data and no credential: it is served over the API.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>
    /// What the trigger compares against later, kept on the wait as <see cref="Models.WorkflowWait.Baseline"/>.
    /// Never served. Null for a trigger that needs none. At most <see cref="Models.WorkflowWait.MaxTextLength"/>
    /// characters: a longer one fails the step.
    /// </summary>
    public string? Baseline { get; init; }

    /// <summary>Why the step cannot wait, or null when it can.</summary>
    public string? Problem { get; init; }

    /// <summary>The step waits for this key, and this value if one is given.</summary>
    public static WorkflowWaitTarget Of(string key, string description, string? expect = null) =>
        new() { Key = key, Description = description, Expect = expect };

    /// <summary>The step cannot wait. The reason is recorded as a permanent failure of the step.</summary>
    public static WorkflowWaitTarget Refused(string problem) => new() { Problem = problem };
}
