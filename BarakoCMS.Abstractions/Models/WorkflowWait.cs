namespace barakoCMS.Models;

/// <summary>What a parked step waits for, and until when.</summary>
/// <remarks>
/// An action returns one with <see cref="barakoCMS.Features.Workflows.WorkflowActionResult.Park"/>,
/// and the runner keeps it on the attempt. It is stored and served over the API, so nothing in it
/// may be personal data or a credential.
///
/// A run can have one open wait at a time, since its steps run in order. The run is found again by
/// <see cref="Kind"/> and <see cref="Key"/>, which is why a trigger puts the thing it watches in
/// <see cref="Key"/>: an entry id, an order number, a ticket reference.
///
/// A <see cref="CallbackKind"/> wait keeps the SHA-256 of its callback id in <see cref="Key"/>, and the
/// id itself is never stored.
/// </remarks>
public sealed class WorkflowWait
{
    /// <summary>The most characters <see cref="Kind"/>, <see cref="Key"/>, <see cref="Expect"/> and <see cref="Baseline"/> may hold each.</summary>
    public const int MaxTextLength = 200;

    /// <summary>The most characters <see cref="Description"/> may hold.</summary>
    public const int MaxDescriptionLength = 300;

    /// <summary>
    /// The <see cref="Kind"/> of a wait for a callback: a Request step that handed its work to an outside
    /// service and waits for that service to post back to the address minted for the send.
    /// </summary>
    public const string CallbackKind = "Callback";

    /// <summary>
    /// Which trigger this wait belongs to, as <see cref="barakoCMS.Features.Workflows.IWorkflowWaitTrigger.Kind"/>
    /// names it.
    /// </summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>
    /// What the trigger watches, as the text a signal names it by. A signal for the same kind and key
    /// can resume the run. For the entry state trigger it is the entry's id.
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// The value the signal has to carry, compared ignoring case, or null for any signal. For the
    /// entry state trigger it is the state.
    /// </summary>
    public string? Expect { get; set; }

    /// <summary>What the run waits for, in a sentence an operator reading the run can follow.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>When the wait ends if nothing resumed the run first.</summary>
    public DateTimeOffset Deadline { get; set; }

    /// <summary>When the run was parked. Set by the runner.</summary>
    public DateTimeOffset? ParkedAt { get; set; }

    /// <summary>
    /// What resumed the run. Null while the run is still waiting. Set by whichever of the two wins the
    /// one claim, and never changed after.
    /// </summary>
    public WorkflowResume? ResumedBy { get; set; }

    /// <summary>When the run was resumed. Null while it is waiting.</summary>
    public DateTimeOffset? ResumedAt { get; set; }

    /// <summary>
    /// For a <see cref="CallbackKind"/> wait, the values read from the callback's body, by output name,
    /// kept until the step records its outcome. For a Decision wait, the option the answer chose
    /// (<c>option</c>) and the user who answered (<c>by</c>), kept for good. Null for every other wait.
    /// Never served over the API, apart from the option of a Decision, which is served as <c>answer</c>.
    /// </summary>
    public Dictionary<string, string>? Received { get; set; }

    /// <summary>
    /// For a Decision wait, who may answer it, resolved when the step began: <c>user:</c> and a user id,
    /// or <c>role:</c> and a role id. Null for every other wait. Never served over the API.
    /// </summary>
    public string? Assignee { get; set; }

    /// <summary>
    /// For a Decision wait, a value made for this park and no other, so an answer authorised against one
    /// park cannot resume the same step parked again after a retry. Null for every other wait. Never
    /// served over the API.
    /// </summary>
    public string? Nonce { get; set; }

    /// <summary>
    /// For a Decision wait, the title of the decision with its placeholders filled, as the list shows it.
    /// Null for every other wait. Plain text: core never renders it as HTML.
    /// </summary>
    public string? Title { get; set; }

    /// <summary>
    /// What a trigger that compares against a past moment took when the step began, so two waits on the
    /// same key can hold different answers. The entry field trigger keeps a fingerprint of the field's
    /// value here, which is a hash of entry data. Null for every other wait. At most
    /// <see cref="MaxTextLength"/> characters: a longer one fails the step. Never served over the API,
    /// blanked in a tenant export, cleared when a met wait resumes or when the step ends.
    /// </summary>
    public string? Baseline { get; set; }

    /// <summary>
    /// For an <c>ActionLink</c> wait that was met, when the newest link confirmed for its entry and transition was
    /// confirmed, read from that link's own mark when the step ended. A later link wait of the run for the same entry
    /// and transition is met only by a link confirmed after this, so the answer this wait took never ends that one,
    /// whatever the clock of the node that ended this step. Null for every other wait. Never served over the API.
    /// </summary>
    public DateTimeOffset? AnsweredAt { get; set; }

    /// <summary>
    /// For a wait that polls, when the next poll is due and how the last ones went. Null for every other wait,
    /// and for a wait stored by a node that cannot poll, which is never polled. Numbers and an enum only, so
    /// nothing a service answered is kept in it. Served only as a summary, never in full.
    /// </summary>
    public WorkflowWaitPoll? Poll { get; set; }

    /// <summary>
    /// When the runner next acts on this wait: the next poll when one is due before the deadline, else the
    /// deadline. A poll that is due at the deadline is made by the deadline's own claim.
    /// </summary>
    internal DateTimeOffset DueAt() => Poll?.NextAt is { } next && next < Deadline ? next : Deadline;
}

/// <summary>Where a polling wait stands: when it is next polled, how often it has been, and how the last poll went.</summary>
/// <remarks>
/// Set by the runner for a trigger that names <see cref="barakoCMS.Features.Workflows.WorkflowWaitTarget.PollEvery"/>.
/// Plain numbers and a name, since the wait is stored and served over the API. A trigger never writes
/// <see cref="NextAt"/>, <see cref="Count"/> or <see cref="LastAt"/>: the runner does, at the end of each poll.
/// </remarks>
public sealed class WorkflowWaitPoll
{
    /// <summary>
    /// When the next poll is due. Null when no poll is due before the deadline, which polls once more when it
    /// comes: the wait made as many polls as one wait may, or the next interval would pass the deadline.
    /// </summary>
    public DateTimeOffset? NextAt { get; set; }

    /// <summary>How many polls were made, bad ones included.</summary>
    public int Count { get; set; }

    /// <summary>When the last poll ended. Null before the first.</summary>
    public DateTimeOffset? LastAt { get; set; }

    /// <summary>How the last poll went. Null before the first.</summary>
    public WorkflowPollOutcome? LastOutcome { get; set; }

    /// <summary>The HTTP status of the last poll, when it had one.</summary>
    public int? LastHttpStatus { get; set; }

    /// <summary>How many polls in a row were bad. A good poll sets it to zero.</summary>
    public int Failures { get; set; }

    /// <summary>The seconds between one poll and the next, fixed when the wait opened.</summary>
    public int EverySeconds { get; set; }
}

/// <summary>How a poll of a waiting step went.</summary>
/// <remarks>Numbered explicitly. Marten stores an enum as its number, so a member goes on the end.</remarks>
public enum WorkflowPollOutcome
{
    /// <summary>The answer was good and the thing waited for is not final yet.</summary>
    Waiting = 0,

    /// <summary>The service answered with a status that is not a success.</summary>
    BadStatus = 1,

    /// <summary>The answer could not be read.</summary>
    NotJson = 2,

    /// <summary>The answer held nothing where the state was looked for, or a value that cannot be one.</summary>
    NoStatus = 3,

    /// <summary>The answer was longer than may be read.</summary>
    TooLarge = 4,

    /// <summary>The service did not answer in time, or could not be reached.</summary>
    TimedOut = 5,

    /// <summary>The service refused the credential, or the poll was refused before it was sent.</summary>
    Refused = 6,

    /// <summary>The poll failed in a way that is none of the above.</summary>
    Unknown = 7,

    /// <summary>The thing waited for is final and failed, so the step failed.</summary>
    Failed = 8,
}

/// <summary>Why a parked step was resumed.</summary>
/// <remarks>Numbered explicitly. Marten stores an enum as its number, so a member goes on the end.</remarks>
public enum WorkflowResume
{
    /// <summary>What the step waited for happened.</summary>
    ConditionMet = 0,

    /// <summary>The deadline passed first.</summary>
    TimedOut = 1,

    /// <summary>
    /// A poll came due. The step is called again to make it and parks again unless the poll found the
    /// thing final. Stored, never served: the run view reads such a wait as open.
    /// </summary>
    Poll = 2,
}
