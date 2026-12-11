namespace barakoCMS.Features.Workflows;

/// <summary>What the runner hands one action of a run.</summary>
public sealed class WorkflowContext
{
    private static readonly IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> NoOutputs =
        new Dictionary<int, IReadOnlyDictionary<string, string>>();

    /// <summary>The action's parameters with their placeholders resolved.</summary>
    public required Dictionary<string, string> Parameters { get; init; }

    /// <summary>The entry that triggered the run. On a Deleted trigger only its id and content type are real.</summary>
    public required Models.Content Content { get; init; }

    /// <summary>The trigger that fired: a content event, a transition or a module's trigger.</summary>
    public required string TriggerEvent { get; init; }

    /// <summary>
    /// This action's position in the run, counting from zero, or -1 when the caller did not say.
    /// </summary>
    public int Ordinal { get; init; } = -1;

    /// <summary>True when this is the undo of the action at <see cref="Ordinal"/>, which can read what that action made.</summary>
    public bool Undoing { get; init; }

    /// <summary>
    /// The sequence of the event that fired the run, or zero when it is not known. An action that
    /// acts for the user behind that event asks which user it was with this.
    /// </summary>
    public long EventSequence { get; init; }

    /// <summary>
    /// The user a run on the Schedule trigger acts as, or null. An action that reads or writes for a
    /// caller does it for this user when it is set, in place of the user behind the event.
    /// </summary>
    /// <remarks>
    /// Set only for a run of a workflow with a recorded saver, after the runner has judged that user
    /// against the rights they hold now. Null for a run an event or a person started.
    /// </remarks>
    public Guid? RunAs { get; init; }

    /// <summary>
    /// When the run was made, as the run stored it. A step that compares with a past moment reads it here
    /// and not from the clock of the node that happens to run the step. Null when the caller did not say.
    /// </summary>
    public DateTimeOffset? RunStartedAt { get; init; }

    /// <summary>
    /// When the latest earlier <c>Wait</c> step of this run that waits for the same thing ended, as the run
    /// stored it, or null when there is none. A step that compares with a past moment may take the later of
    /// this and <see cref="RunStartedAt"/>, so a second wait in one run is not answered by what ended the first.
    /// "The same thing" is the runner's reading of the step's <c>Until</c>, <c>Transition</c>, <c>Target</c>
    /// and <c>ContentType</c> parameters. An attempt retried does not count its own earlier try.
    /// </summary>
    public DateTimeOffset? EarlierWaitEndedAt { get; init; }

    /// <summary>The tenant the run belongs to.</summary>
    public string TenantId { get; init; } = string.Empty;

    /// <summary>
    /// Why this call is the second half of a step that parked, or null when it is the first call.
    /// </summary>
    /// <remarks>
    /// A step that returned <see cref="WorkflowActionResult.Park"/> is called again once it is resumed,
    /// with its parameters as they were when the run was queued. The wait it opened is in
    /// <see cref="Wait"/>.
    /// </remarks>
    public Models.WorkflowResume? Resumed { get; init; }

    /// <summary>The wait this step opened when it parked, set with <see cref="Resumed"/>. Null otherwise.</summary>
    public Models.WorkflowWait? Wait { get; init; }

    /// <summary>
    /// The one-time callback address the runner minted for this send, on the first call of a Request,
    /// Webhook or Publish step that resumes on a callback. Null for every other call.
    /// </summary>
    internal CallbackHandoff? Callback { get; init; }

    /// <summary>
    /// What earlier actions of this run produced and the workflow captured, by the action's
    /// position counting from zero, then by name.
    /// </summary>
    /// <remarks>
    /// Only captured outputs of actions that succeeded are here. An action that has not run yet,
    /// failed, or produced nothing the workflow captured has no entry.
    /// </remarks>
    public IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> Outputs { get; init; } = NoOutputs;

    /// <summary>
    /// The stored files earlier actions of this run declared they made
    /// (<see cref="WorkflowActionResult.ProducedFiles"/>), by the action's position counting from
    /// zero.
    /// </summary>
    /// <remarks>
    /// Only actions that succeeded are here, and only files of this run. An id that appears in an
    /// output or a parameter but not here was not made by this run.
    /// </remarks>
    public IReadOnlyDictionary<int, IReadOnlyList<Guid>> ProducedFiles { get; init; } = NoFiles;

    private static readonly IReadOnlyDictionary<int, IReadOnlyList<Guid>> NoFiles =
        new Dictionary<int, IReadOnlyList<Guid>>();
}

/// <summary>
/// The callback address minted for one send. It holds the id itself, so it lives for the one call that
/// sends the request and is never stored, logged or returned.
/// </summary>
internal sealed class CallbackHandoff(string id, string hash, DateTimeOffset expiresAt, string url)
{
    /// <summary>The id as the outside service is given it. Secret.</summary>
    public string Id { get; } = id;

    /// <summary>The SHA-256 of <see cref="Id"/> in lower case hex, which is all that is stored.</summary>
    public string Hash { get; } = hash;

    /// <summary>When the address stops working.</summary>
    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    /// <summary>The whole address, holding <see cref="Id"/>. Secret.</summary>
    public string Url { get; } = url;

    /// <summary>
    /// Set when the id was derived instead of drawn at random, for a step that does not send the address
    /// itself and leaves it to a sender. What it holds opens nothing.
    /// </summary>
    public DerivedCallback? Derived { get; init; }

    /// <summary>Never the id: a log line or an exception message that names this object stays safe.</summary>
    public override string ToString() => nameof(CallbackHandoff);
}

/// <summary>
/// What a sender needs to derive the id of a <see cref="CallbackHandoff"/> again: the random part and the
/// address up to the id, and the step's position in its run.
/// </summary>
/// <param name="Nonce">The random part of the derivation, in base64url.</param>
/// <param name="Route">The address up to the id, without a trailing slash.</param>
/// <param name="Ordinal">The position of the step in its run.</param>
internal sealed record DerivedCallback(string Nonce, string Route, int Ordinal);
