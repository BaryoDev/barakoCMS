using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Models;

namespace barakoCMS.Features.Workflows;

/// <summary>A workflow as the API describes it, rather than as it is stored.</summary>
/// <remarks>
/// See <c>Features/Roles/RoleResponse</c> for the reasoning. <see cref="CreateWorkflowRequest"/> is
/// the same separation on the way in.
/// </remarks>
internal sealed class WorkflowResponse
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string TriggerContentType { get; init; } = string.Empty;

    /// <summary>Every content type the workflow fires for, including <see cref="TriggerContentType"/>.</summary>
    /// <remarks>Filled for a workflow saved before the list existed too, so a reader can use this alone.</remarks>
    public List<string> TriggerContentTypes { get; init; } = new();
    public string TriggerEvent { get; init; } = string.Empty;

    /// <summary>Every event the workflow fires on, including <see cref="TriggerEvent"/>.</summary>
    public List<string> TriggerEvents { get; init; } = new();
    public Dictionary<string, string> Conditions { get; init; } = new();
    public List<WorkflowActionResponse> Actions { get; init; } = new();

    /// <summary>Whether the workflow fires. True for a workflow saved before it could be switched off.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>What runs the workflow. Null for the built-in runner.</summary>
    public string? Executor { get; init; }

    /// <summary>The cron expression of a scheduled workflow. Left out otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Schedule { get; init; }

    /// <summary>The zone the schedule is read in: <c>tenant</c> or an IANA id. Left out when there is no schedule.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ScheduleTimeZone { get; init; }

    /// <summary>The catch-up rule of the schedule. Left out when there is no schedule.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ScheduleCatchUp { get; init; }

    /// <summary>
    /// The next five due times in UTC, on the response to a save of a scheduled workflow. Left out
    /// otherwise.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<DateTime>? NextDueTimes { get; set; }
    /// <summary>The role told when a run fails. Null for nobody.</summary>
    public string? NotifyRoleOnFailure { get; init; }

    /// <summary>
    /// The person who last saved the workflow, which is whom its runs on a schedule act as. Left out
    /// when none is recorded: a workflow saved before this was kept, by a service principal, or from
    /// the host's own configuration file.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? LastSavedBy { get; init; }

    /// <summary>
    /// The placeholder warnings, on the response to a save: an array, empty when there are none.
    /// </summary>
    /// <remarks>
    /// Left out of every response that did not look (the list, and switching a workflow on or off),
    /// so an empty array always means the templates were checked and are clean.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ValidationError>? Warnings { get; set; }

    /// <summary>The response to a save, carrying what the validation warned about.</summary>
    public static WorkflowResponse Saved(WorkflowDefinition w, List<ValidationError> warnings)
    {
        var response = From(w);
        response.Warnings = warnings;
        return response;
    }

    public static WorkflowResponse From(WorkflowDefinition w) => new()
    {
        Id = w.Id,
        Name = w.Name,
        TriggerContentType = w.TriggerContentType,
        TriggerContentTypes = WorkflowTriggers.ContentTypes(w),
        TriggerEvent = w.TriggerEvent,
        TriggerEvents = WorkflowTriggers.Events(w),
        Conditions = w.Conditions ?? [],
        Actions = (w.Actions ?? []).Select(WorkflowActionResponse.From).ToList(),
        Enabled = w.Enabled,
        Executor = WorkflowExecutors.ForRun(w),
        Schedule = w.Schedule,
        ScheduleTimeZone = w.Schedule is null ? null : w.ScheduleTimeZone ?? WorkflowSchedule.TenantZone,
        ScheduleCatchUp = w.Schedule is null ? null : w.ScheduleCatchUp ?? WorkflowSchedule.CatchUpOnce,
        NotifyRoleOnFailure = w.NotifyRoleOnFailure,
        LastSavedBy = w.LastSavedBy,
    };
}

/// <summary>An action with its secret replaced by whether there is one.</summary>
/// <remarks>
/// The stored value is ciphertext, so returning it would not hand out the secret, but a response
/// shape with nowhere to put it cannot be made to do that by a later change that forgets why. Same
/// reasoning as <c>EmailSettingsResponse.ApiKeySet</c>.
///
/// The children a Conditional carries in <c>ThenActions</c> and <c>ElseActions</c> get the same
/// treatment inside that JSON: credential-named keys are left out, on the child and in its
/// parameters, and each child gains a
/// <c>SecretSet</c> of its own. A branch that cannot be read that way is not returned at all, since
/// nothing has looked inside it.
/// </remarks>
internal sealed class WorkflowActionResponse
{
    public string Type { get; init; } = string.Empty;
    public Dictionary<string, string> Parameters { get; init; } = new();
    public bool SecretSet { get; init; }

    /// <summary>A short name for the step, or null when it has none.</summary>
    public string? Label { get; init; }

    /// <summary>Continue or Halt. Continue for an action saved without the setting, or with null, and Halt for a Wait step saved so.</summary>
    public WorkflowFailurePolicy OnFailure { get; init; }

    /// <summary>
    /// The branches of a Conditional left out of <see cref="Parameters"/> because they are not a
    /// JSON array of actions the Conditional can run (see
    /// <see cref="WebhookSigning.IsReadableBranch"/>). Such a branch never runs.
    /// </summary>
    public List<string> UnreadableBranches { get; init; } = new();

    /// <summary>The outputs of this action kept on a run. Empty when it keeps none.</summary>
    public List<string> Capture { get; init; } = new();

    /// <summary>What undoes this action, with its secret left out the same way. Null when nothing does.</summary>
    public WorkflowCompensationResponse? Compensate { get; init; }

    public static WorkflowActionResponse From(WorkflowAction a)
    {
        var parameters = WebhookSigning.WithoutSecret(a.Type, a.Parameters, out var unreadableBranches);

        return new()
        {
            Type = a.Type,
            Parameters = parameters,
            SecretSet = WebhookSigning.HasSecret(a.Parameters),
            Label = a.Label,
            OnFailure = Actions.WaitAction.PolicyOf(a),
            UnreadableBranches = unreadableBranches,
            Capture = a.Capture ?? [],
            Compensate = a.Compensate is { } undo
                ? new WorkflowCompensationResponse
                {
                    Type = undo.Type,
                    Parameters = WebhookSigning.WithoutSecret(undo.Type, undo.Parameters ?? []),
                    SecretSet = WebhookSigning.HasSecret(undo.Parameters ?? []),
                }
                : null,
        };
    }
}

/// <summary>A compensation as the API describes it: its credentials left out, as on an action.</summary>
internal sealed class WorkflowCompensationResponse
{
    public string Type { get; init; } = string.Empty;
    public Dictionary<string, string> Parameters { get; init; } = new();
    public bool SecretSet { get; init; }
}
