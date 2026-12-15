namespace barakoCMS.Models;

public class WorkflowDefinition
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TriggerContentType { get; set; } = string.Empty; // e.g., "PurchaseOrder"

    /// <summary>
    /// More content types this workflow fires for, alongside <see cref="TriggerContentType"/>.
    /// </summary>
    /// <remarks>
    /// The workflow fires for <see cref="TriggerContentType"/> and for every entry here, so neither
    /// field overrides the other. A workflow saved before this existed has no list and fires for its
    /// single type, as it always did. Saving through the API stores both: the list holds every type
    /// and <see cref="TriggerContentType"/> holds the first, so a reader that only knows the single
    /// field still sees a type the workflow fires for.
    /// </remarks>
    public List<string> TriggerContentTypes { get; set; } = new();

    public string TriggerEvent { get; set; } = string.Empty; // e.g., "Created", "Updated"

    /// <summary>
    /// More events this workflow fires on, alongside <see cref="TriggerEvent"/>.
    /// </summary>
    /// <remarks>
    /// Read the same way as <see cref="TriggerContentTypes"/>: the workflow fires on
    /// <see cref="TriggerEvent"/> and on every entry here, a workflow saved before this existed has
    /// no list and fires on its single event, and saving through the API stores every event in the
    /// list and the first in <see cref="TriggerEvent"/>.
    /// </remarks>
    public List<string> TriggerEvents { get; set; } = new();
    public Dictionary<string, string> Conditions { get; set; } = new(); // e.g., "Status" == "Approved"
    public List<WorkflowAction> Actions { get; set; } = new();

    /// <summary>Whether the workflow fires. On unless it was switched off.</summary>
    /// <remarks>
    /// A definition stored before this existed has no such field and reads as on, so nothing stops
    /// firing on upgrade. Switched off, it starts no runs, and the runner cancels a run it had
    /// already queued when it reaches it, so switching it back on does not send what was waiting.
    /// </remarks>
    public bool Enabled { get; set; } = true;

    /// <summary>What runs this workflow. Null for the built-in runner, which is every workflow's default.</summary>
    /// <remarks>
    /// Routing and not replacement: a run goes to the executor its workflow names, and every other
    /// workflow is untouched. Only the built-in runner exists today, so a save naming anything else
    /// is refused. Copied onto a run when it is queued.
    /// </remarks>
    public string? Executor { get; set; }

    /// <summary>
    /// A 5-field cron expression (minute, hour, day of month, month, day of week). Read only when
    /// the workflow's trigger is <see cref="WorkflowEvents.Schedule"/>.
    /// </summary>
    public string? Schedule { get; set; }

    /// <summary>
    /// The zone <see cref="Schedule"/> is read in: <c>tenant</c> for the time zone in the site
    /// settings (UTC when there is none), or an IANA id such as <c>Asia/Manila</c>. Null reads as
    /// <c>tenant</c>.
    /// </summary>
    public string? ScheduleTimeZone { get; set; }

    /// <summary>
    /// What a schedule does for due times that passed while no host was running: <c>once</c> fires
    /// one run for the latest missed time, <c>each</c> fires a run for every missed time (the latest
    /// 24 at most), <c>skip</c> fires none for a missed time. Null reads as <c>once</c>.
    /// </summary>
    public string? ScheduleCatchUp { get; set; }

    /// <summary>
    /// When the schedule was saved. A schedule with no earlier run counts due times from here, so a
    /// new schedule does not fire for a time before it existed. Set by the server.
    /// </summary>
    public DateTime? ScheduleArmedAt { get; set; }

    /// <summary>
    /// The module that seeded this workflow, or null for a workflow a person or a document made.
    /// </summary>
    /// <remarks>
    /// Set by <c>ModuleWorkflows.SeedAsync</c>. A module-owned workflow belongs to the module's
    /// code, so config apply never plans to delete it and refuses a document that names it with
    /// other content, and config export leaves it out. A definition stored before this existed has
    /// no owner and reads as not module-owned until its module's next seed marks it.
    /// </remarks>
    public string? OwnerModule { get; set; }

    /// <summary>
    /// The person who last saved this definition. Set by the server on every save through the API or
    /// a configuration document a person applied, and never read from a request.
    /// </summary>
    /// <remarks>
    /// A run of a workflow on the Schedule trigger acts as this user, judged against their rights as
    /// they are when the run's steps start. Null for a definition saved before this was kept, by a
    /// service principal, by the host's own configuration file, or seeded by a module. A run of such a
    /// definition acts as nobody, as it always did.
    /// </remarks>
    public Guid? LastSavedBy { get; set; }

    /// <summary>
    /// The tenant <see cref="LastSavedBy"/> saved this in. A copy of the definition in another tenant
    /// names a user who may not belong there, so its scheduled runs act as nobody.
    /// </summary>
    public string? LastSavedInTenant { get; set; }

    /// <summary>
    /// True for a definition a tenant import wrote from an archive and nobody has saved since. It has no saver, and a
    /// definition with no saver acts as nobody, which judges no rights, so it starts no run (on an event, a clock, a manual
    /// start or a fan out) until a person saves it, which clears the mark. Stored additively: a definition written before this
    /// existed reads false.
    /// </summary>
    public bool Imported { get; set; }

    /// <summary>The role told when a run of this workflow fails, or null for nobody.</summary>
    public string? NotifyRoleOnFailure { get; set; }

    /// <summary>Fires the workflow relative to a date field of an entry, instead of on an event. Null for an event workflow.</summary>
    /// <remarks>
    /// A schedule workflow ignores <see cref="TriggerEvents"/>: its stored <see cref="TriggerEvent"/>
    /// is <c>schedule:</c> plus its name, which no event carries, so nothing else can fire it.
    /// </remarks>
    public ScheduleTrigger? DateSchedule { get; set; }
}

/// <summary>When a schedule workflow fires: an offset from a date field, for the entries of one type.</summary>
public sealed class ScheduleTrigger
{
    /// <summary>The content type whose entries are swept.</summary>
    public string ContentType { get; set; } = string.Empty;

    /// <summary>The field of the entry's data that holds the date, as ISO text.</summary>
    public string DateField { get; set; } = string.Empty;

    /// <summary>Signed number plus m, h or d, for example <c>-24h</c>. Negative fires before the date.</summary>
    public string Offset { get; set; } = "0m";

    /// <summary>Only entries in this lifecycle state fire. Null for any state.</summary>
    public string? InState { get; set; }

    /// <summary>Data fields that must hold these values, compared as text, like a workflow's conditions.</summary>
    public Dictionary<string, string> Where { get; set; } = new();
}

public class WorkflowAction
{
    public string Type { get; set; } = string.Empty; // "Email", "SMS", "Webhook"
    public Dictionary<string, string> Parameters { get; set; } = new(); // e.g., "To": "admin@example.com"

    /// <summary>
    /// A short name for this step, shown where a run lists its actions. Null for an action with none.
    /// </summary>
    /// <remarks>
    /// Copied onto a run's action when the run is queued, like the parameters, so renaming it later
    /// does not rewrite the runs that came before.
    /// </remarks>
    public string? Label { get; set; }

    /// <summary>What a run does with the actions after this one when this one fails.</summary>
    /// <remarks>
    /// An action stored before this existed has no such field and reads as
    /// <see cref="WorkflowFailurePolicy.Continue"/>, which is what every run did before it.
    ///
    /// Nullable so a request that sends its optional fields as null is not refused. Null, or left
    /// out, means Continue for every action but a <c>Wait</c> step, which means Halt: a step that
    /// timed out or could not wait has not got what the steps after it were waiting for. Setting
    /// it says what is meant, for a Wait too.
    /// </remarks>
    public WorkflowFailurePolicy? OnFailure { get; set; }

    /// <summary>
    /// The outputs of this action that are kept on the run, by name. Nothing is kept when it is
    /// empty or null.
    /// </summary>
    /// <remarks>
    /// An allowlist, because an output is usually a third party's response, and the run record is
    /// stored and served over the API. A name not listed here is dropped when the outcome is
    /// recorded and never reaches the database. A later action reads a kept one as
    /// <c>{{actions.N.name}}</c>, N being this action's position counting from zero. Copied onto a
    /// run when it is queued, like the parameters.
    /// </remarks>
    public List<string>? Capture { get; set; }

    /// <summary>
    /// What undoes this action when the run is rolled back. Null when nothing can, which is the
    /// default and is reported as not compensated rather than as fine.
    /// </summary>
    /// <remarks>
    /// A run is rolled back when an action set to <see cref="WorkflowFailurePolicy.Halt"/> fails for
    /// good, if any action of the workflow declares a compensation, and when an operator abandons
    /// it. The actions that succeeded are undone one at a time, the last first. The compensation can
    /// read this action's captured outputs as <c>{{actions.N.name}}</c>, which is how it names the
    /// thing it is undoing. Copied onto a run when it is queued, like the parameters.
    /// </remarks>
    public WorkflowCompensation? Compensate { get; set; }
}

/// <summary>The action that undoes another one.</summary>
public class WorkflowCompensation
{
    /// <summary>An action type, as in <see cref="WorkflowAction.Type"/>. A Conditional is not accepted.</summary>
    public string Type { get; set; } = string.Empty;

    public Dictionary<string, string> Parameters { get; set; } = new();
}

/// <summary>Whether the actions after a failed one still run.</summary>
/// <remarks>
/// Per action, because both answers are right for their own case. Notifications are independent,
/// and skipping the tweet because the mail server was down is a surprise. A chain is not: filing
/// the document after the journal entry failed carries on as though it had succeeded.
///
/// Numbered explicitly. Marten stores an enum as its number, so a member goes on the end.
/// </remarks>
public enum WorkflowFailurePolicy
{
    /// <summary>The actions after this one run whatever happens to it.</summary>
    Continue = 0,

    /// <summary>
    /// Nothing after this action runs until it has succeeded. While it waits on a retry the actions
    /// after it wait too, and once it has failed for good, or ended Unknown, they are skipped.
    /// </summary>
    Halt = 1,
}
