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

    /// <summary>
    /// Asks the outside world how the thing the step waits for stands. Called by the runner each time a poll
    /// comes due, for a trigger whose <see cref="WorkflowWaitTarget.PollEvery"/> is set, and once more at the
    /// deadline before the step takes its timeout.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A poll is made again whenever a node that was making it stops before it records the outcome, so it has
    /// to be safe to repeat: read, never write. It has ten seconds, and a poll that runs longer is counted as a
    /// bad one. Only a wait that polls is asked, a scratch tenant's (a configuration test's) never is for a
    /// module's kind, and an exception that leaves it is a bad poll. The default says
    /// <see cref="WorkflowPollResult.Waiting"/>, so a trigger that does not poll compiles unchanged.
    /// </para>
    /// <para>
    /// Nothing it returns is stored except the outputs of a finished poll, which the workflow captures by name.
    /// The runner keeps the time of the next poll and the count, not the trigger.
    /// </para>
    /// </remarks>
    /// <param name="context">The step's context, with its parameters resolved again for this poll.</param>
    /// <param name="wait">The wait as it is stored, with what it watches in <see cref="Models.WorkflowWait.Key"/>.</param>
    /// <param name="ct">Cancellation token, which ends at the poll's time limit.</param>
    Task<WorkflowPollResult> PollAsync(WorkflowContext context, Models.WorkflowWait wait, CancellationToken ct) =>
        Task.FromResult(WorkflowPollResult.Waiting());
}

/// <summary>How one poll of a waiting step went.</summary>
/// <remarks>
/// Made with <see cref="Waiting"/>, <see cref="Done"/>, <see cref="Failed"/> or <see cref="Bad"/>. A final state
/// is the trigger's to judge: done continues the run with the outputs, failed fails the step for good and says why.
/// A bad poll is one that could not tell, such as a service that did not answer. Three in a row fail the step.
/// </remarks>
public sealed record WorkflowPollResult
{
    private enum Kind { Waiting, Done, Failed, Bad }

    private readonly Kind _kind;

    private WorkflowPollResult(Kind kind) => _kind = kind;

    /// <summary>True when the thing is final and good, and the step continues with <see cref="Outputs"/>.</summary>
    public bool IsDone => _kind == Kind.Done;

    /// <summary>True when the thing is final and failed, and the step fails for good with <see cref="Reason"/>.</summary>
    public bool IsFailed => _kind == Kind.Failed;

    /// <summary>True when the poll could not tell. It counts against the three bad polls in a row.</summary>
    public bool IsBad => _kind == Kind.Bad;

    /// <summary>True when the poll was good and the thing is not final yet.</summary>
    public bool IsWaiting => _kind == Kind.Waiting;

    /// <summary>For a done poll, the values the step ends with, by name. The workflow captures the ones it wants.</summary>
    public IReadOnlyDictionary<string, string> Outputs { get; private init; } = new Dictionary<string, string>();

    /// <summary>For a failed poll, why, as the step's error. Stored and served: no credential and no personal data.</summary>
    public string? Reason { get; private init; }

    /// <summary>For a bad poll, what went wrong. Kept as the last outcome of the wait.</summary>
    public Models.WorkflowPollOutcome Outcome { get; private init; } = Models.WorkflowPollOutcome.Waiting;

    /// <summary>The HTTP status of the answer, when the poll had one. Kept as the last status of the wait.</summary>
    public int? HttpStatus { get; private init; }

    /// <summary>The poll was good and the thing is not final yet. The next poll is one interval away.</summary>
    /// <param name="httpStatus">The status of the answer, or null.</param>
    public static WorkflowPollResult Waiting(int? httpStatus = null) => new(Kind.Waiting) { HttpStatus = httpStatus };

    /// <summary>The thing is final and good. The step ends met and continues with these outputs.</summary>
    /// <param name="outputs">Values by name. The step adds <c>result</c>, which a trigger cannot set.</param>
    /// <param name="httpStatus">The status of the answer, or null.</param>
    public static WorkflowPollResult Done(IReadOnlyDictionary<string, string>? outputs = null, int? httpStatus = null) =>
        new(Kind.Done) { Outputs = new Dictionary<string, string>(outputs ?? new Dictionary<string, string>(), StringComparer.Ordinal), HttpStatus = httpStatus };

    /// <summary>The thing is final and failed. The step fails for good with this reason.</summary>
    /// <param name="reason">Why, in a sentence an operator can follow. It is stored and served, so it holds no credential and no personal data.</param>
    /// <param name="httpStatus">The status of the answer, or null.</param>
    public static WorkflowPollResult Failed(string reason, int? httpStatus = null) => new(Kind.Failed) { Reason = reason, HttpStatus = httpStatus };

    /// <summary>The poll could not tell how the thing stands.</summary>
    /// <param name="outcome">What went wrong. <see cref="Models.WorkflowPollOutcome.Refused"/> and a status of 401 or 403 fail the step at once.</param>
    /// <param name="httpStatus">The status of the answer, or null.</param>
    public static WorkflowPollResult Bad(Models.WorkflowPollOutcome outcome, int? httpStatus = null) =>
        new(Kind.Bad) { Outcome = outcome, HttpStatus = httpStatus };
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

    /// <summary>
    /// How often the runner asks <see cref="IWorkflowWaitTrigger.PollAsync"/> how the thing stands, or null for a
    /// trigger that does not poll. A whole number of seconds from one minute to 24 hours, such that the step's
    /// timeout holds at most 500 polls. The runner refuses a step that asks for more, whatever the trigger is.
    /// </summary>
    public TimeSpan? PollEvery { get; init; }

    /// <summary>Why the step cannot wait, or null when it can.</summary>
    public string? Problem { get; init; }

    /// <summary>The step waits for this key, and this value if one is given.</summary>
    public static WorkflowWaitTarget Of(string key, string description, string? expect = null) =>
        new() { Key = key, Description = description, Expect = expect };

    /// <summary>The step cannot wait. The reason is recorded as a permanent failure of the step.</summary>
    public static WorkflowWaitTarget Refused(string problem) => new() { Problem = problem };
}
