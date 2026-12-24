using barakoCMS.Features.EmailTemplates;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Features.Workflows.Decisions;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.Extensions.Configuration;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// Interface for workflow schema validation.
/// </summary>
public interface IWorkflowSchemaValidator
{
    /// <summary>
    /// Validate a workflow definition.
    /// </summary>
    /// <param name="workflow">The workflow definition to validate.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>Validation result with any errors found.</returns>
    WorkflowValidationResult Validate(WorkflowDefinition workflow, CancellationToken ct = default);

    /// <summary>
    /// Validate a workflow definition, including the checks that need to read the triggering
    /// content type.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="Validate"/> because a trigger naming a lifecycle transition can only
    /// be checked against the type that declares it, and that is a database read. The default
    /// implementation exists so an existing implementor still compiles; it skips the lifecycle check,
    /// so anything that saves a workflow calls this and not <see cref="Validate"/>.
    /// </remarks>
    Task<WorkflowValidationResult> ValidateAsync(WorkflowDefinition workflow, CancellationToken ct = default)
        => Task.FromResult(Validate(workflow, ct));

    /// <summary>
    /// The same, for a workflow saved together with others, as a configuration document does. The
    /// workflows a ForEach step starts are looked for among <paramref name="whole"/>, every workflow
    /// the tenant will hold once the document is applied, and not only among the stored ones.
    /// </summary>
    /// <remarks>
    /// The default ignores <paramref name="whole"/>, so an existing implementor still compiles.
    /// </remarks>
    Task<WorkflowValidationResult> ValidateAsync(
        WorkflowDefinition workflow, IReadOnlyList<WorkflowDefinition>? whole, CancellationToken ct = default)
        => ValidateAsync(workflow, ct);
}

/// <summary>
/// Validates workflow definitions against schema and business rules.
/// </summary>
public class WorkflowSchemaValidator : IWorkflowSchemaValidator
{
    private readonly IWorkflowPluginRegistry _pluginRegistry;
    private readonly IQuerySession _session;
    private readonly bool _allowInsecureSignedUrls;
    private readonly WorkflowTriggerRegistry _triggers;
    private readonly WorkflowExecutors _executors;
    private readonly IReadOnlyList<IWorkflowWaitTrigger> _waitTriggers;
    private readonly bool _linksOn;
    private readonly TimeSpan _linkLifetime;

    /// <summary>The validator the host builds, which also accepts the triggers modules registered.</summary>
    /// <param name="waitTriggers">The wait triggers a Wait step may name. Null reads as the ones core ships.</param>
    internal WorkflowSchemaValidator(
        IWorkflowPluginRegistry pluginRegistry, IQuerySession session, IConfiguration? configuration, WorkflowTriggerRegistry triggers,
        WorkflowExecutors executors, IEnumerable<IWorkflowWaitTrigger>? waitTriggers = null)
    {
        _waitTriggers = waitTriggers?.ToList()
            ?? [new EntryStateWaitTrigger(session), new EntryFieldWaitTrigger(session), new ActionLinkWaitTrigger(session),
                new PollWaitTrigger(session)];
        _linksOn = ActionLinkTokenIssuer.IsSet(configuration);
        _linkLifetime = ActionLinkTokenIssuer.LifetimeIn(configuration);
        _executors = executors;
        _pluginRegistry = pluginRegistry;
        _session = session;
        _allowInsecureSignedUrls = WebhookSigning.AllowsInsecureSignedUrls(configuration);
        _triggers = triggers;
    }

    private string TriggerChoices => $"Trigger event must be one of: {string.Join(", ", _triggers.Names)}";

    public WorkflowValidationResult Validate(WorkflowDefinition workflow, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new WorkflowValidationResult { IsValid = true };

        // Validate basic fields
        if (string.IsNullOrWhiteSpace(workflow.Name))
        {
            result.Errors.Add(new ValidationError
            {
                Field = "name",
                Message = "Workflow name is required"
            });
            result.IsValid = false;
        }

        // TriggerContentType and TriggerContentTypes together name the types, so either one is
        // enough. A blank entry in the list is refused rather than skipped: it is a type the caller
        // meant to name and did not, and skipping it saves a workflow that never fires for it.
        var listed = workflow.TriggerContentTypes ?? [];
        for (var i = 0; i < listed.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(listed[i]))
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"triggerContentTypes[{i}]",
                    Message = "A trigger content type cannot be blank"
                });
                result.IsValid = false;
            }
        }

        if (WorkflowTriggers.ContentTypes(workflow).Count == 0 && !listed.Any(string.IsNullOrWhiteSpace))
        {
            result.Errors.Add(new ValidationError
            {
                Field = "triggerContentType",
                Message = "Trigger content type is required"
            });
            result.IsValid = false;
        }

        // The same reading as the content types: TriggerEvent and TriggerEvents together name the
        // events, either one is enough, and a blank or unknown entry in the list is refused.
        var listedEvents = workflow.TriggerEvents ?? [];
        for (var i = 0; i < listedEvents.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(listedEvents[i]))
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"triggerEvents[{i}]",
                    Message = "A trigger event cannot be blank"
                });
                result.IsValid = false;
            }
            else if (!_triggers.IsRegistered(listedEvents[i]))
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"triggerEvents[{i}]",
                    Message = TriggerChoices
                });
                result.IsValid = false;
            }
        }

        if (WorkflowTriggers.Events(workflow).Count == 0 && !listedEvents.Any(string.IsNullOrWhiteSpace))
        {
            result.Errors.Add(new ValidationError
            {
                Field = "triggerEvent",
                Message = "Trigger event is required"
            });
            result.IsValid = false;
        }

        // Validate trigger event is a known value
        if (!string.IsNullOrWhiteSpace(workflow.TriggerEvent) && !_triggers.IsRegistered(workflow.TriggerEvent))
        {
            result.Errors.Add(new ValidationError
            {
                Field = "triggerEvent",
                Message = TriggerChoices
            });
            result.IsValid = false;
        }

        ValidateExecutor(workflow, result);
        ValidateSchedule(workflow, result);

        ValidateActionList(workflow, result);

        return result;
    }

    private void ValidateActionList(WorkflowDefinition workflow, WorkflowValidationResult result)
    {
        // Validate actions
        if (workflow.Actions == null || workflow.Actions.Count == 0)
        {
            result.Errors.Add(new ValidationError
            {
                Field = "actions",
                Message = "At least one action is required"
            });
            result.IsValid = false;
        }
        else
        {
            var branchTypes = new BranchTypeBudget();
            for (int i = 0; i < workflow.Actions.Count; i++)
            {
                ValidateActionAt(workflow.Actions[i], i, result);
                RefuseWaitChildren(workflow.Actions[i], $"actions[{i}]", result);
                RefuseUnknownBranchTypes(workflow.Actions[i]?.Type, workflow.Actions[i]?.Parameters, $"actions[{i}]", result, branchTypes);
            }

            RefuseWaitWithoutEntry(workflow, result);

            AddWarnings(workflow, result);
        }
    }

    /// <summary>
    /// A workflow on the Schedule trigger needs a cron expression and a known zone, and anything
    /// else must not carry one: a schedule on a workflow that never reads it looks set and is not.
    /// </summary>
    private static void ValidateSchedule(WorkflowDefinition workflow, WorkflowValidationResult result)
    {
        var scheduled = WorkflowTriggers.Events(workflow).Contains(WorkflowEvents.Schedule, StringComparer.Ordinal);

        void Refuse(string field, string message)
        {
            result.Errors.Add(new ValidationError { Field = field, Message = message });
            result.IsValid = false;
        }

        if (!scheduled)
        {
            if (!string.IsNullOrWhiteSpace(workflow.Schedule))
                Refuse("schedule", "A schedule needs the Schedule trigger event");
            return;
        }

        if (string.IsNullOrWhiteSpace(workflow.Schedule))
            Refuse("schedule", "A Schedule trigger needs a cron expression");
        else if (WorkflowSchedule.Parse(workflow.Schedule) is null)
            Refuse("schedule", "Schedule must be a 5-field cron expression: minute hour day-of-month month day-of-week");

        if (!WorkflowSchedule.IsKnownZone(workflow.ScheduleTimeZone))
            Refuse("scheduleTimeZone", "Schedule time zone must be 'tenant' or an IANA id such as Asia/Manila");

        if (!WorkflowSchedule.IsKnownCatchUp(workflow.ScheduleCatchUp))
            Refuse("scheduleCatchUp", "Schedule catch-up must be 'once', 'each' or 'skip'");
    }

    private void ValidateExecutor(WorkflowDefinition workflow, WorkflowValidationResult result)
    {
        if (!_executors.IsKnown(workflow.Executor))
        {
            result.Errors.Add(new ValidationError
            {
                Field = "executor",
                Message = $"Executor must be left out or one of: {string.Join(", ", _executors.Names)}"
            });
            result.IsValid = false;
        }
    }

    private void AddWarnings(WorkflowDefinition workflow, WorkflowValidationResult result)
    {
        var onTransition = WorkflowTriggers.Events(workflow).Any(WorkflowEvents.IsTransition);
        for (int i = 0; i < workflow.Actions.Count; i++)
        {
            AddPlaceholderWarnings(workflow.Actions[i], $"actions[{i}]", onTransition, result, depth: 0, _pluginRegistry);
        }

        AddOutputWarnings(workflow.Actions, result, _pluginRegistry);
        AddLinkWaitWarnings(workflow, result);
    }

    /// <summary>
    /// Warns about a Wait on ActionLink when links are off here, and when its timeout is longer than a link
    /// lives. Warnings and not errors: the setting can differ between where a workflow is written and where
    /// it runs, and a link that lapses leaves the run waiting for its deadline, which is a choice.
    /// </summary>
    private void AddLinkWaitWarnings(WorkflowDefinition workflow, WorkflowValidationResult result)
    {
        for (var i = 0; i < workflow.Actions.Count; i++)
        {
            var action = workflow.Actions[i];
            if (action?.Type != "Wait" || action.Parameters is null
                || action.Parameters.GetValueOrDefault("Until")?.Trim() != ActionLinkWaitTrigger.KindName)
            {
                continue;
            }

            var field = $"actions[{i}].parameters.Until";
            if (!_linksOn && !TryAddWarning(result, field,
                    "Action links are not turned on here (Workflows:ActionLinks:Enabled), so a run that reaches this step fails. "
                    + "The setting can differ where the workflow runs."))
            {
                return;
            }

            if (WorkflowWaitLimits.TryParseTimeout(action.Parameters.GetValueOrDefault("Timeout"), out var timeout, out _)
                && timeout > _linkLifetime
                && !TryAddWarning(result, field,
                    $"Timeout is longer than the {_linkLifetime.TotalHours:0} hours a link lives (Workflows:ActionLinks:ExpiryHours). "
                    + "A link that lapses is not told to the step, which then waits for its deadline."))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Warns about every <c>{{actions.N.name}}</c> that cannot be filled: an action at or after the
    /// one reading it, one that does not exist, or a name that action does not capture.
    /// </summary>
    /// <remarks>
    /// Warnings and not errors. Before step outputs existed the same text was a placeholder the
    /// engine sent as written, which saved with a warning, and a workflow that saved then must
    /// still save. At run time an unfilled reference fails the action rather than sending it.
    /// </remarks>
    private static void AddOutputWarnings(List<WorkflowAction> actions, WorkflowValidationResult result, IWorkflowPluginRegistry registry)
    {
        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            if (action?.Parameters is null)
            {
                continue;
            }

            foreach (var (name, template) in action.Parameters)
            {
                var field = $"actions[{i}].parameters.{name}";
                var resolvedByTheAction = ActionParameters.IsResolvedByTheAction(action.Type ?? string.Empty, name, registry)
                    && !ActionParameters.ReadsStepOutputsItself(action.Type ?? string.Empty, name)
                    && !PollWaitTrigger.IsJobParameter(action.Type, name);

                var read = resolvedByTheAction && BranchParameters.IsBranch(action.Type, name) ? WithoutAttachmentsOfChildren(template, 0) : template;
                foreach (var (ordinal, output) in ActionOutputs.References(read))
                {
                    if (result.Warnings.Count >= MaxPlaceholderWarnings)
                    {
                        return;
                    }

                    string? message =
                        resolvedByTheAction ? $"Step outputs are not read inside this parameter, so {{{{actions.{ordinal}.{output}}}}} is sent as written."
                        : ordinal >= i ? $"{{{{actions.{ordinal}.{output}}}}} reads action {ordinal}, which does not run before this one, so this action fails until it is fixed."
                        : actions[ordinal]?.Capture?.Contains(output, StringComparer.Ordinal) != true
                            ? $"{{{{actions.{ordinal}.{output}}}}} reads '{output}', which action {ordinal} does not capture, so this action fails until it is added to that action's capture."
                        : null;

                    if (message is not null)
                    {
                        result.Warnings.Add(new ValidationError { Field = field, Message = message });
                    }
                }
            }

            // A compensation runs after the action it undoes, so it may read that action's own
            // outputs as well as earlier ones.
            foreach (var (name, template) in action.Compensate?.Parameters ?? [])
            {
                foreach (var (ordinal, output) in ActionOutputs.References(template))
                {
                    if (result.Warnings.Count >= MaxPlaceholderWarnings)
                    {
                        return;
                    }

                    var message = ordinal > i || ordinal >= actions.Count
                        ? $"{{{{actions.{ordinal}.{output}}}}} reads action {ordinal}, which runs after the action this undoes, so the compensation fails until it is fixed."
                        : actions[ordinal]?.Capture?.Contains(output, StringComparer.Ordinal) != true
                            ? $"{{{{actions.{ordinal}.{output}}}}} reads '{output}', which action {ordinal} does not capture, so the compensation fails until it is added to that action's capture."
                            : null;

                    if (message is not null)
                    {
                        result.Warnings.Add(new ValidationError { Field = $"actions[{i}].compensate.parameters.{name}", Message = message });
                    }
                }
            }
        }
    }

    /// <summary>How many placeholder warnings one validation lists. The last entry says when there are more.</summary>
    internal const int MaxPlaceholderWarnings = 50;

    /// <summary>How far into nested Conditional branches the placeholders are read.</summary>
    internal const int MaxWarningDepth = 5;

    private static readonly System.Text.RegularExpressions.Regex StepOutputReference = new(
        @"\{\{\s*actions\.[0-9]",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether an action carries branches of child actions at all. A Webhook or a Publish does only when it
    /// names a <c>ResumeOn</c>, so one that never had branches is not read for them now. The secret and
    /// rights walks read their branches either way, so nothing in one is left unchecked there.
    /// </summary>
    private static bool CarriesBranches(string? actionType, IReadOnlyDictionary<string, string>? parameters) =>
        BranchParameters.Carries(actionType)
        && (!(string.Equals(actionType, "Webhook", StringComparison.OrdinalIgnoreCase)
                || string.Equals(actionType, "Publish", StringComparison.OrdinalIgnoreCase))
            || CallbackAttempts.NamesResumeOn(actionType, parameters));

    /// <summary>
    /// A branch's text with the attachments of its child emails left out. A step output named there
    /// has its own warning on the child, so the branch does not say it a second time.
    /// </summary>
    private static string WithoutAttachmentsOfChildren(string? branch, int depth)
    {
        var text = new System.Text.StringBuilder();
        foreach (var child in ChildActions(branch))
        {
            foreach (var (name, value) in child.Parameters ?? [])
            {
                if (ActionParameters.ReadsStepOutputsItself(child.Type ?? string.Empty, name))
                {
                    continue;
                }

                text.Append(BranchParameters.IsBranch(child.Type, name) && depth < MaxWarningDepth ? WithoutAttachmentsOfChildren(value, depth + 1) : value).Append(' ');
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// Lists every placeholder of an action that the runner will send as written. Never an error:
    /// a template has always been allowed to hold text the runner does not know.
    /// </summary>
    /// <remarks>
    /// A Conditional's condition is skipped, since the action reads it itself, and its branches are
    /// read as the child actions they hold. A branch that is not such a list is passed over here;
    /// the response already names it as unreadable.
    /// </remarks>
    private static void AddPlaceholderWarnings(
        WorkflowAction action, string field, bool onTransition, WorkflowValidationResult result, int depth,
        IWorkflowPluginRegistry registry)
    {
        if (action?.Parameters is null) return;

        foreach (var (name, template) in action.Parameters)
        {
            if (result.Warnings.Count > MaxPlaceholderWarnings) return;

            if (depth > 0
                && ActionParameters.ReadsStepOutputsItself(action.Type ?? string.Empty, name)
                && template is not null
                && StepOutputReference.IsMatch(template))
            {
                result.Warnings.Add(new ValidationError
                {
                    Field = $"{field}.parameters.{name}",
                    Message = "This reads the output of an earlier step, and a step inside a Conditional is not given the run's "
                            + "step outputs, so the file cannot be attached. Move the email out of the Conditional."
                });
            }

            if (ActionParameters.IsResolvedByTheAction(action.Type ?? string.Empty, name, registry)
                && !PollWaitTrigger.IsJobParameter(action.Type, name))
            {
                if (depth < MaxWarningDepth && !name.Equals("Condition", StringComparison.OrdinalIgnoreCase))
                {
                    var children = ChildActions(template);
                    for (var i = 0; i < children.Count; i++)
                    {
                        AddPlaceholderWarnings(children[i], $"{field}.parameters.{name}[{i}]", onTransition, result, depth + 1, registry);
                    }
                }

                continue;
            }

            foreach (var message in PlaceholderWarnings(action.Type, name, template, onTransition))
            {
                if (result.Warnings.Count == MaxPlaceholderWarnings)
                {
                    result.Warnings.Add(new ValidationError
                    {
                        Field = "actions",
                        Message = $"More than {MaxPlaceholderWarnings} placeholder warnings. Only the first {MaxPlaceholderWarnings} are listed"
                    });
                    return;
                }

                result.Warnings.Add(new ValidationError { Field = $"{field}.parameters.{name}", Message = message });
            }
        }
    }

    /// <summary>The warnings for one parameter of one action.</summary>
    /// <remarks>
    /// A warning quotes the placeholder it is about, so a parameter the responses leave out as a
    /// credential (<see cref="WebhookSigning.IsSensitiveParameterName"/>) is counted and not quoted.
    ///
    /// UpdateField and CreateTask write their parameters into an entry. A user's address written
    /// there is served by delivery when the field is public on a deliverable type, so it is said at
    /// save. Said and not refused: which entry and field the action writes can itself be a
    /// placeholder, so the save cannot tell a public field from a private one.
    /// </remarks>
    private static IEnumerable<string> PlaceholderWarnings(string? actionType, string name, string? template, bool onTransition)
    {
        // Past the cap the cap warning already says it is sent as written, so the problems are not repeated.
        var past = template is { Length: > TemplateExpression.MaxTemplateLength };

        if (WebhookSigning.IsSensitiveParameterName(name))
        {
            var count = past ? 0 : TemplateExpression.Problems(template, onTransition).Count();
            if (count > 0)
            {
                yield return $"This parameter holds {count} placeholder(s) that will be sent as written. "
                           + "It is a credential, so its text is not shown here.";
            }

            yield break;
        }

        foreach (var problem in past ? [] : TemplateExpression.Problems(template, onTransition))
        {
            yield return problem;
        }

        if (actionType is "UpdateField" or "CreateTask" && TemplateExpression.NamesAddress(template))
        {
            yield return "This writes a user's email address into an entry. "
                       + "If the field it lands in is public on a deliverable content type, delivery serves the address.";
        }
    }

    private static List<WorkflowAction> ChildActions(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch)) return [];

        try
        {
            var children = System.Text.Json.JsonSerializer.Deserialize<List<WorkflowAction>>(branch) ?? [];
            return children.Where(child => child is not null).ToList();
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Everything <see cref="Validate"/> checks, plus that a trigger naming a transition names one
    /// the triggering content type actually declares.
    /// </summary>
    /// <remarks>
    /// A workflow that names an undeclared transition saves happily and then never fires, and a
    /// workflow that never fires looks identical to one that fires and fails. Refusing it here is
    /// the only moment that is cheap to correct.
    ///
    /// This also settles the casing. Trigger matching compares TriggerEvent with an equality query, while
    /// the lifecycle matches a transition name case insensitively, so "transition:approve" against a
    /// transition declared "Approve" would validate and then never match an event. The declared
    /// spelling is handed back in <see cref="WorkflowValidationResult.NormalisedTriggerEvent"/> for
    /// the caller to store.
    /// </remarks>
    public Task<WorkflowValidationResult> ValidateAsync(WorkflowDefinition workflow, CancellationToken ct = default) =>
        ValidateAsync(workflow, null, ct);

    public async Task<WorkflowValidationResult> ValidateAsync(
        WorkflowDefinition workflow, IReadOnlyList<WorkflowDefinition>? whole, CancellationToken ct = default)
    {
        var result = Validate(workflow, ct);
        await AddTemplateWarningsAsync(workflow, result, ct);
        await AddInlineLinkWarningsAsync(workflow, result, ct);
        await AddPublishErrorsAsync(workflow, result, ct);
        await AddRequestSchemeErrorsAsync(workflow, result, ct);
        await AddPollRequestErrorsAsync(workflow, result, ct);
        await AddForEachErrorsAsync(workflow, whole, result, ct);
        await AddDecisionRoleErrorsAsync(workflow, result, ct);

        var events = WorkflowTriggers.Events(workflow);
        if (!events.Any(e => WorkflowEvents.TransitionName(e) is { Length: > 0 }))
        {
            return result;
        }

        // In the order Events gives them, so the first is TriggerEvent whenever that field is set.
        var normalised = new List<string>(events.Count);
        var transitionsValid = true;

        foreach (var triggerEvent in events)
        {
            var transition = WorkflowEvents.TransitionName(triggerEvent);
            if (transition is null or { Length: 0 })
            {
                normalised.Add(triggerEvent);
                continue;
            }

            // The single field when the trigger came from it, the list entry otherwise, so a
            // request that sent only the list is not told about a field it never sent.
            var field = string.Equals(triggerEvent, workflow.TriggerEvent, StringComparison.Ordinal)
                ? "triggerEvent"
                : $"triggerEvents[{(workflow.TriggerEvents ?? []).IndexOf(triggerEvent)}]";

            var (valid, spelling) = await DeclaredSpellingAsync(workflow, transition, field, result, ct);
            transitionsValid &= valid;
            normalised.Add(spelling is null ? triggerEvent : WorkflowEvents.ForTransition(spelling));
        }

        if (!transitionsValid)
        {
            result.IsValid = false;
            return result;
        }

        result.NormalisedTriggerEvents = normalised.Distinct(StringComparer.Ordinal).ToList();

        if (WorkflowEvents.TransitionName(workflow.TriggerEvent) is { Length: > 0 }
            && WorkflowEvents.IsTransition(normalised[0]))
        {
            result.NormalisedTriggerEvent = normalised[0];
        }

        return result;
    }

    /// <summary>
    /// Refuses a Decision whose <c>AssigneeRole</c> names more than one role this tenant reaches. A role
    /// that does not exist yet is left to the run, which fails with that reason.
    /// </summary>
    private async Task AddDecisionRoleErrorsAsync(WorkflowDefinition workflow, WorkflowValidationResult result, CancellationToken ct)
    {
        for (var i = 0; i < (workflow.Actions?.Count ?? 0); i++)
        {
            var action = workflow.Actions![i];
            var name = action?.Type == "Decision" ? action.Parameters?.GetValueOrDefault(DecisionAssigneeNames.Role)?.Trim() : null;
            if (string.IsNullOrEmpty(name) || name.Length > DecisionOptions.MaxRoleLength || name.Contains("{{", StringComparison.Ordinal)) continue;

            if ((await DecisionAssignee.ReachableRolesAsync(_session, name, ct)).Count > 1)
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"actions[{i}].parameters.{DecisionAssigneeNames.Role}",
                    Message = "More than one role this tenant reaches has that name, so it does not say who may answer. Rename one of them",
                });
                result.IsValid = false;
            }
        }
    }

    /// <summary>
    /// Refuses a ForEach step whose target workflow does not exist in this tenant, has a ForEach of
    /// its own, cannot be started for an entry, or does not run on the type its query finds.
    /// </summary>
    private async Task AddForEachErrorsAsync(
        WorkflowDefinition workflow, IReadOnlyList<WorkflowDefinition>? whole, WorkflowValidationResult result, CancellationToken ct)
    {
        if (workflow.Actions is null) return;

        foreach (var (field, message) in await ForEachTargets.RefusalsAsync(_session, workflow, whole, ct))
        {
            result.Errors.Add(new ValidationError { Field = field, Message = message });
            result.IsValid = false;
        }
    }

    /// <summary>
    /// Refuses a Publish action whose payload is not a JSON object of text, names a placeholder outside
    /// the allowlist, or names a field its trigger type does not mark Public.
    /// </summary>
    /// <remarks>
    /// Only the workflow's own actions are read, not the children of a Conditional. The action checks
    /// again when it runs, so a child cannot send what a top-level action may not.
    /// </remarks>
    private async Task AddPublishErrorsAsync(WorkflowDefinition workflow, WorkflowValidationResult result, CancellationToken ct)
    {
        if (workflow.Actions is null) return;

        List<ContentTypeDefinition>? definitions = null;

        for (var i = 0; i < workflow.Actions.Count; i++)
        {
            var action = workflow.Actions[i];
            if (action is null || !string.Equals(action.Type, "Publish", StringComparison.Ordinal)) continue;

            var payload = action.Parameters?.GetValueOrDefault(PublishPayload.PayloadParameter);
            if (string.IsNullOrWhiteSpace(payload)) continue;

            if (definitions is null)
            {
                definitions = [];
                foreach (var contentType in WorkflowTriggers.ContentTypes(workflow))
                {
                    var definition = await _session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(contentType, ct);
                    if (definition is not null) definitions.Add(definition);
                }
            }

            foreach (var problem in PublishPayload.Problems(payload, definitions, CallbackAttempts.WantsCallback(action.Type, action.Parameters)))
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"actions[{i}].parameters.{PublishPayload.PayloadParameter}",
                    Message = problem,
                });
                result.IsValid = false;
            }
        }
    }

    /// <summary>
    /// A Request that resumes on a callback is refused when its connector's base URL is http, unless the
    /// deployment opted in, since the one-time address goes in what it sends.
    /// </summary>
    /// <remarks>
    /// A Request has no Url of its own: the address is the connector's base URL, read here through the
    /// request definition the step names. Only the workflow's own steps are read, and a step whose request
    /// or connector is not stored yet passes, since the action checks the address it composes when it runs.
    /// </remarks>
    private async Task AddRequestSchemeErrorsAsync(WorkflowDefinition workflow, WorkflowValidationResult result, CancellationToken ct)
    {
        if (workflow.Actions is null || _allowInsecureSignedUrls)
        {
            return;
        }

        for (var i = 0; i < workflow.Actions.Count; i++)
        {
            var action = workflow.Actions[i];
            if (action is null || !string.Equals(action.Type, "Request", StringComparison.Ordinal)
                || !CallbackAttempts.WantsCallback(action.Type, action.Parameters))
            {
                continue;
            }

            var slug = action.Parameters?.GetValueOrDefault("Request");
            if (string.IsNullOrWhiteSpace(slug))
            {
                continue;
            }

            var definition = await _session.Query<RequestDefinition>().Live().FirstOrDefaultAsync(r => r.Slug == slug, ct);
            if (definition is null)
            {
                continue;
            }

            var connector = await _session.Query<Connector>().Live().FirstOrDefaultAsync(c => c.Slug == definition.ConnectorSlug, ct);
            if (connector is null || !WebhookSigning.IsInsecureSignedUrl(connector.BaseUrl, action.Parameters!, false, carriesCallback: true))
            {
                continue;
            }

            result.Errors.Add(new ValidationError
            {
                Field = $"actions[{i}].parameters.Request",
                Message = WebhookSigning.InsecureCallbackUrlReason,
            });
            result.IsValid = false;
        }
    }

    /// <summary>
    /// Refuses a polling Wait whose request is stored and is not one a poll may send, or whose Job reads what that
    /// request's connector may not be sent. A request that is not stored yet passes, and the step refuses it when
    /// it opens, as it does one edited after this save.
    /// </summary>
    private async Task AddPollRequestErrorsAsync(WorkflowDefinition workflow, WorkflowValidationResult result, CancellationToken ct)
    {
        for (var i = 0; i < (workflow.Actions?.Count ?? 0); i++)
        {
            var action = workflow.Actions![i];
            if (action is null || !PollWaitTrigger.IsPoll(action))
            {
                continue;
            }

            var slug = action.Parameters.GetValueOrDefault(PollWaitTrigger.RequestParameter)?.Trim();
            if (string.IsNullOrEmpty(slug))
            {
                continue;
            }

            var definition = await _session.Query<RequestDefinition>().Live().FirstOrDefaultAsync(r => r.Slug == slug, ct);
            if (definition is not null && PollWaitTrigger.DefinitionProblem(slug, definition) is { } problem)
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"actions[{i}].parameters.{PollWaitTrigger.RequestParameter}",
                    Message = problem,
                });
                result.IsValid = false;
            }

            if (action.Parameters.GetValueOrDefault(PollWaitTrigger.JobParameter) is { } job
                && !RequestIsNotCopied(definition)
                && await PollJobRefusalAsync(workflow, definition, job, ct) is { } refused)
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"actions[{i}].parameters.{PollWaitTrigger.JobParameter}",
                    Message = refused,
                });
                result.IsValid = false;
            }
        }
    }

    // A configuration test copies no requests, so there is no connector to judge Job against there. Nothing
    // is sent in a test, and the step judges Job again wherever it has a request.
    private bool RequestIsNotCopied(RequestDefinition? definition) =>
        definition is null && ScratchTenants.IsScratch(TenantScopes.SlugFor(_session.TenantId));

    /// <summary>Why Job reads what may not be sent, for one of the types the workflow triggers on, or null.</summary>
    private async Task<string?> PollJobRefusalAsync(
        WorkflowDefinition workflow, RequestDefinition? definition, string job, CancellationToken ct)
    {
        // With no stored request there is no connector, so only Public fields pass.
        var connector = definition is null
            ? null
            : await _session.Query<Connector>().Live().FirstOrDefaultAsync(c => c.Slug == definition.ConnectorSlug, ct);
        var grants = ConnectorGrants.SetOf(connector?.AllowedFields);
        var (template, _) = PollWaitTrigger.WithoutReferences(job);
        var types = (workflow.TriggerContentTypes ?? []).Append(workflow.TriggerContentType)
            .Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var type in types)
            {
                var schema = await AccountContentTypes.ResolveAsync(_session, type, ct);
                if (schema is not null && RequestComposer.JobRefusal(template, schema, grants) is { } refused)
                {
                    return refused;
                }
            }
        }
        catch (TemplateScanException ex)
        {
            return ex.Message;
        }

        return null;
    }

    /// <summary>How many distinct templates one validation reads.</summary>
    internal const int MaxTemplatesChecked = 20;

    /// <summary>
    /// For each Email action that names a template, what the save of an inline subject and body
    /// would have said about the template's text, and whether it can be sent at all.
    /// </summary>
    /// <remarks>
    /// Warnings and never errors. A workflow may be saved before its template is written or
    /// published, and the template can change after the save, so the send checks again. Only the
    /// workflow's own actions are read, not the children of a Conditional.
    /// </remarks>
    private async Task AddTemplateWarningsAsync(WorkflowDefinition workflow, WorkflowValidationResult result, CancellationToken ct)
    {
        if (workflow.Actions is null) return;

        var onTransition = WorkflowTriggers.Events(workflow).Any(WorkflowEvents.IsTransition);
        var read = new Dictionary<string, (RenderedTemplate? Rendered, string? Error)>(StringComparer.OrdinalIgnoreCase);
        var lifecycles = await LifecyclesOfAsync(workflow, ct);

        for (var i = 0; i < workflow.Actions.Count; i++)
        {
            var action = workflow.Actions[i];
            if (action is null
                || !string.Equals(action.Type, "Email", StringComparison.Ordinal)
                || action.Parameters?.GetValueOrDefault(EmailTemplateRenderer.TemplateParameter) is not { } name
                || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (!read.TryGetValue(name.Trim(), out var found))
            {
                if (read.Count == MaxTemplatesChecked)
                {
                    result.Warnings.Add(new ValidationError
                    {
                        Field = "actions",
                        Message = $"More than {MaxTemplatesChecked} email templates are named. Only the first {MaxTemplatesChecked} were checked"
                    });
                    return;
                }

                found = await EmailTemplateRenderer.ForSendingAsync(_session, name, ct);
                read[name.Trim()] = found;
            }

            var field = $"actions[{i}].parameters.{EmailTemplateRenderer.TemplateParameter}";
            if (found.Rendered is null)
            {
                result.Warnings.Add(new ValidationError { Field = field, Message = $"{found.Error} Until that changes this action fails." });
                continue;
            }

            foreach (var (source, message) in EmailTemplateRenderer.Warnings(found.Rendered, onTransition))
            {
                if (result.Warnings.Count >= MaxPlaceholderWarnings) return;
                result.Warnings.Add(new ValidationError { Field = field, Message = $"In the template's {source}: {message}" });
            }

            foreach (var (source, text) in found.Rendered.Sources)
            {
                foreach (var (type, lifecycle) in lifecycles)
                {
                    foreach (var message in TemplateExpression.UndeclaredTransitionLinks(text, lifecycle, type))
                    {
                        if (!TryAddWarning(result, field, $"In the template's {source}: {message}")) return;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Warns about a <c>links.transition</c> or <c>links.action</c> in an action's own parameters, its
    /// compensation or a Conditional's branches that names a transition a content type does not declare.
    /// </summary>
    private async Task AddInlineLinkWarningsAsync(WorkflowDefinition workflow, WorkflowValidationResult result, CancellationToken ct)
    {
        if (workflow.Actions is null) return;

        var lifecycles = await LifecyclesOfAsync(workflow, ct);
        for (var i = 0; i < workflow.Actions.Count; i++)
        {
            if (!AddInlineLinkWarnings(workflow.Actions[i], $"actions[{i}]", lifecycles, result, 0, _pluginRegistry)) return;
        }
    }

    /// <returns>False once the warnings are at their cap and the notice is added.</returns>
    private static bool AddInlineLinkWarnings(
        WorkflowAction action, string field, List<(string Type, LifecycleDefinition? Lifecycle)> lifecycles,
        WorkflowValidationResult result, int depth, IWorkflowPluginRegistry registry)
    {
        if (action?.Parameters is null) return true;

        foreach (var (name, text) in action.Parameters)
        {
            if (WebhookSigning.IsSensitiveParameterName(name)) continue;

            if (ActionParameters.IsResolvedByTheAction(action.Type ?? string.Empty, name, registry))
            {
                if (depth >= MaxWarningDepth || name.Equals("Condition", StringComparison.OrdinalIgnoreCase)) continue;

                var children = ChildActions(text);
                for (var c = 0; c < children.Count; c++)
                {
                    if (!AddInlineLinkWarnings(children[c], $"{field}.parameters.{name}[{c}]", lifecycles, result, depth + 1, registry)) return false;
                }

                continue;
            }

            if (!AddLinkWarnings(text, $"{field}.parameters.{name}", lifecycles, result)) return false;
        }

        foreach (var (name, text) in action.Compensate?.Parameters ?? [])
        {
            if (!WebhookSigning.IsSensitiveParameterName(name)
                && !AddLinkWarnings(text, $"{field}.compensate.parameters.{name}", lifecycles, result))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AddLinkWarnings(
        string? text, string field, List<(string Type, LifecycleDefinition? Lifecycle)> lifecycles, WorkflowValidationResult result)
    {
        foreach (var (type, lifecycle) in lifecycles)
        {
            foreach (var message in TemplateExpression.UndeclaredTransitionLinks(text, lifecycle, type))
            {
                if (!TryAddWarning(result, field, message)) return false;
            }
        }

        return true;
    }

    /// <returns>False when the warnings are at their cap: the notice is added once and nothing more is.</returns>
    private static bool TryAddWarning(WorkflowValidationResult result, string field, string message)
    {
        if (result.Warnings.Count > MaxPlaceholderWarnings) return false;

        if (result.Warnings.Count == MaxPlaceholderWarnings)
        {
            result.Warnings.Add(new ValidationError
            {
                Field = "actions",
                Message = $"More than {MaxPlaceholderWarnings} placeholder warnings. Only the first {MaxPlaceholderWarnings} are listed"
            });
            return false;
        }

        result.Warnings.Add(new ValidationError { Field = field, Message = message });
        return true;
    }

    /// <summary>The lifecycle of each content type the workflow names that exists. A missing type is refused elsewhere.</summary>
    private async Task<List<(string Type, LifecycleDefinition? Lifecycle)>> LifecyclesOfAsync(WorkflowDefinition workflow, CancellationToken ct)
    {
        var lifecycles = new List<(string, LifecycleDefinition?)>();
        foreach (var type in WorkflowTriggers.ContentTypes(workflow))
        {
            if (await _session.Query<ContentTypeDefinition>().FirstNamedAsync(type, ct) is { } definition)
                lifecycles.Add((type, definition.Lifecycle));
        }

        return lifecycles;
    }

    /// <summary>
    /// Checks one transition against every content type the workflow names, adding an error for each
    /// type that does not declare it.
    /// </summary>
    /// <returns>
    /// Whether every type declares it, and the declared spelling. The spelling is null when the
    /// workflow names no type, which <see cref="Validate"/> has already refused.
    /// </returns>
    private async Task<(bool Valid, string? Spelling)> DeclaredSpellingAsync(
        WorkflowDefinition workflow, string transition, string field, WorkflowValidationResult result, CancellationToken ct)
    {
        // Every named type is checked, and every failure reported, so a list with two mistakes is
        // not fixed one save at a time.
        string? spelling = null;
        string? spelledBy = null;
        var transitionValid = true;

        foreach (var contentType in WorkflowTriggers.ContentTypes(workflow))
        {
            var definition = await _session.Query<ContentTypeDefinition>()
                .FirstNamedAsync(contentType, ct);

            // A missing type is refused rather than passed over. Skipping the check when the thing to
            // check against is absent is how a validation quietly stops validating, and here it would
            // let through exactly the workflow that never fires.
            if (definition is null)
            {
                result.Errors.Add(new ValidationError
                {
                    Field = field,
                    Message = $"Content type '{contentType}' does not exist, so its transitions cannot be checked",
                });
                transitionValid = false;
                continue;
            }

            var declared = definition.Lifecycle?.Transitions ?? new List<StateTransition>();
            var match = declared.FirstOrDefault(t => string.Equals(t.Name, transition, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                var available = declared.Count == 0
                    ? "(none)"
                    : string.Join(", ", declared.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal));

                result.Errors.Add(new ValidationError
                {
                    Field = field,
                    Message = $"'{transition}' is not a transition on '{contentType}'. Declared transitions: {available}",
                });
                transitionValid = false;
                continue;
            }

            // A trigger is stored once and matched by equality, so the types have to agree on how
            // the transition is spelled, or the workflow would fire for some of them and not others.
            if (spelling is null)
            {
                spelling = match.Name;
                spelledBy = contentType;
            }
            else if (!string.Equals(spelling, match.Name, StringComparison.Ordinal))
            {
                result.Errors.Add(new ValidationError
                {
                    Field = field,
                    Message = $"'{spelledBy}' declares the transition as '{spelling}' and '{contentType}' as '{match.Name}'. "
                            + "One workflow matches one spelling, so use a workflow per spelling",
                });
                transitionValid = false;
            }
        }

        return (transitionValid, spelling);
    }

    /// <summary>
    /// Refuses an onFailure on a child of a Conditional, in either branch.
    /// </summary>
    /// <remarks>
    /// A child has no policy: the Conditional fails or succeeds as one action. Accepted and
    /// ignored, a chain written inside a branch would look as though it stops and would not.
    ///
    /// Any casing of the type, the branch name and the key, the way the branches are matched where
    /// their credentials are handled. A branch that is not a JSON list is left to the checks that
    /// read branches, and never runs.
    /// </remarks>
    private static void RefuseChildPolicies(WorkflowAction action, string fieldPrefix, WorkflowValidationResult result)
    {
        if (action.Parameters is null) return;
        if (!CarriesBranches(action.Type, action.Parameters)) return;

        foreach (var (name, json) in action.Parameters)
        {
            if (string.IsNullOrWhiteSpace(json)) continue;
            if (!BranchParameters.IsWalked(action.Type, name)) continue;

            try
            {
                using var branch = System.Text.Json.JsonDocument.Parse(json);
                if (branch.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) continue;

                var child = 0;
                foreach (var element in branch.RootElement.EnumerateArray())
                {
                    if (element.ValueKind == System.Text.Json.JsonValueKind.Object
                        && element.EnumerateObject().Any(p => string.Equals(NameOf(p), "onFailure", StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Errors.Add(new ValidationError
                        {
                            Field = $"{fieldPrefix}.parameters.{name}[{child}].onFailure",
                            Message = "An action inside a Conditional has no onFailure. Set it on the Conditional, which fails or succeeds as one action"
                        });
                        result.IsValid = false;
                    }

                    child++;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Not JSON, so there is no child to look at. The action refuses the branch when it runs.
            }
        }
    }

    /// <summary>
    /// Refuses a Wait inside a branch of a Conditional or the OnTimeout of a Wait, at any depth. A
    /// branch runs inside one attempt and cannot park it, so the step would save and then fail when
    /// the branch ran.
    /// </summary>
    /// <remarks>
    /// Not cut at <see cref="MaxWarningDepth"/> as the warnings are, since a refusal that stops looking
    /// lets the step through. The walk still ends: each branch is JSON text inside the JSON text of its
    /// parent, so its quotes are escaped once more per level and the text at least doubles, and the
    /// request size bounds the depth to a few dozen levels.
    /// </remarks>
    private static void RefuseWaitChildren(WorkflowAction? action, string fieldPrefix, WorkflowValidationResult result)
    {
        if (action?.Parameters is null) return;
        if (!CarriesBranches(action.Type, action.Parameters)) return;

        foreach (var (name, json) in action.Parameters)
        {
            if (string.IsNullOrWhiteSpace(json) || !BranchParameters.IsWalked(action.Type, name)) continue;

            try
            {
                using var branch = System.Text.Json.JsonDocument.Parse(json);
                if (branch.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) continue;

                var child = 0;
                foreach (var element in branch.RootElement.EnumerateArray())
                {
                    if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        var type = element.EnumerateObject()
                            .FirstOrDefault(p => string.Equals(NameOf(p), "type", StringComparison.OrdinalIgnoreCase)).Value;
                        var field = $"{fieldPrefix}.parameters.{name}[{child}]";

                        if (string.Equals(TextOf(type), "Wait", StringComparison.OrdinalIgnoreCase))
                        {
                            result.Errors.Add(new ValidationError
                            {
                                Field = $"{field}.type",
                                Message = "A Wait cannot be inside a branch, since a branch runs inside one action and cannot wait. Put the Wait among the workflow's own actions"
                            });
                            result.IsValid = false;
                        }
                        else if (string.Equals(TextOf(type), "Decision", StringComparison.OrdinalIgnoreCase))
                        {
                            result.Errors.Add(new ValidationError
                            {
                                Field = $"{field}.type",
                                Message = "A Decision cannot be inside a branch, since a branch runs inside one action and cannot wait. Put the Decision among the workflow's own actions"
                            });
                            result.IsValid = false;
                        }
                        else if (ResumingType(element) is { } resuming)
                        {
                            result.Errors.Add(new ValidationError
                            {
                                Field = $"{field}.parameters",
                                Message = $"A {resuming} that resumes on a callback cannot be inside a branch, since a branch runs inside one action and cannot wait. Put the {resuming} among the workflow's own actions"
                            });
                            result.IsValid = false;
                        }
                        else if (ChildActions($"[{element.GetRawText()}]") is [var nested])
                        {
                            RefuseWaitChildren(nested, field, result);
                        }
                    }

                    child++;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Not JSON: the branch is reported as unreadable elsewhere and never runs.
            }
        }
    }

    /// <summary>
    /// Refuses a missing or unregistered action type, wherever the step sits.
    /// </summary>
    /// <returns>True when the type is registered.</returns>
    private bool RefuseUnregisteredType(string? type, string fieldPrefix, WorkflowValidationResult result)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{fieldPrefix}.type",
                Message = "Action type is required"
            });
            result.IsValid = false;
            return false;
        }

        if (!_pluginRegistry.IsActionRegistered(type))
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{fieldPrefix}.type",
                Message = $"Unknown action type '{type}'. Available types: {string.Join(", ", _pluginRegistry.GetAllActions().Select(a => a.Type))}"
            });
            result.IsValid = false;
            return false;
        }

        return true;
    }

    /// <summary>How many unknown or missing types one validation lists from inside branches.</summary>
    internal const int MaxBranchTypeErrors = 50;

    /// <summary>The errors the branch walk has listed so far, shared by every step of one workflow.</summary>
    private sealed class BranchTypeBudget
    {
        public int Listed;
        public bool Spent;
    }

    /// <summary>
    /// Refuses a step with a missing or unregistered type inside a branch of child actions (a
    /// Conditional's ThenActions and ElseActions, the OnTimeout of a Wait or a Request), at any depth,
    /// named by the same field path a top-level step gets.
    /// </summary>
    /// <remarks>
    /// A branch is JSON text in a parameter, so nothing else reads it until the run. Left unchecked
    /// the step saves and the run fails when the branch is taken. A branch that is not a JSON list is
    /// left to the checks that read branches. Like <see cref="RefuseWaitChildren"/> it is not cut at a
    /// depth, since a refusal that stops looking lets the step through. It is cut at
    /// <see cref="MaxBranchTypeErrors"/> errors and says so, since each one lists the registered types.
    ///
    /// A child's type is read by its exact name, <c>Type</c>, as the runner reads it: a child written
    /// <c>type</c> runs as a step with no type, so it is refused as one.
    /// </remarks>
    private void RefuseUnknownBranchTypes(
        string? type, Dictionary<string, string>? parameters, string fieldPrefix, WorkflowValidationResult result, BranchTypeBudget budget)
    {
        if (parameters is null || !CarriesBranches(type, parameters)) return;

        foreach (var (name, json) in parameters)
        {
            if (budget.Spent) return;
            if (string.IsNullOrWhiteSpace(json) || !BranchParameters.IsWalked(type, name)) continue;

            try
            {
                using var branch = System.Text.Json.JsonDocument.Parse(json);
                if (branch.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) continue;

                var child = 0;
                foreach (var element in branch.RootElement.EnumerateArray())
                {
                    if (budget.Spent) break;

                    if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        RefuseUnknownBranchChild(element, $"{fieldPrefix}.parameters.{name}[{child}]", result, budget);
                    }

                    child++;
                }
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
            {
                // Not JSON, or text that holds half of a surrogate pair, which parses and throws when
                // read. The branch is reported as unreadable elsewhere and never runs.
            }
        }
    }

    private void RefuseUnknownBranchChild(
        System.Text.Json.JsonElement element, string field, WorkflowValidationResult result, BranchTypeBudget budget)
    {
        var type = TextOf(element.EnumerateObject().FirstOrDefault(p => NameOf(p) == "Type").Value);

        if (string.IsNullOrWhiteSpace(type) || !_pluginRegistry.IsActionRegistered(type))
        {
            if (budget.Listed == MaxBranchTypeErrors)
            {
                budget.Spent = true;
                result.Errors.Add(new ValidationError
                {
                    Field = "actions",
                    Message = $"More than {MaxBranchTypeErrors} actions inside branches have a missing or unknown type. Only the first {MaxBranchTypeErrors} are listed"
                });
                result.IsValid = false;
                return;
            }

            budget.Listed++;
            RefuseUnregisteredType(type, field, result);
            return;
        }

        if (!BranchParameters.Carries(type)) return;

        var parametersValue = element.EnumerateObject().FirstOrDefault(p => NameOf(p) == "Parameters").Value;
        if (parametersValue.ValueKind != System.Text.Json.JsonValueKind.Object) return;

        // Only the branches and ResumeOn are read: any other parameter may hold text that cannot be read as a
        // string. ResumeOn is what tells a Webhook's OnTimeout is a branch.
        var nested = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in parametersValue.EnumerateObject())
        {
            var key = NameOf(property);
            if (key is not null
                && (BranchParameters.IsWalked(type, key)
                    || string.Equals(key, CallbackAttempts.ResumeOnParameter, StringComparison.OrdinalIgnoreCase))
                && TextOf(property.Value) is { } text)
            {
                nested[key] = text;
            }
        }

        if (!CarriesBranches(type, nested)) return;

        RefuseUnknownBranchTypes(type, nested, field, result, budget);
    }

    /// <summary>
    /// The type of a child action in a branch that names a <c>ResumeOn</c> (in any casing of the parameter),
    /// or null when it is not a step that may resume on a callback or names none.
    /// </summary>
    private static string? ResumingType(System.Text.Json.JsonElement child)
    {
        var type = TextOf(child.EnumerateObject().FirstOrDefault(p => string.Equals(NameOf(p), "type", StringComparison.OrdinalIgnoreCase)).Value);
        if (!CallbackAttempts.CanResumeOnCallback(type)) return null;

        var parameters = child.EnumerateObject().FirstOrDefault(p => string.Equals(NameOf(p), "parameters", StringComparison.OrdinalIgnoreCase)).Value;
        var resumes = parameters.ValueKind == System.Text.Json.JsonValueKind.Object
            && parameters.EnumerateObject().Any(p => string.Equals(NameOf(p), "ResumeOn", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(TextOf(p.Value)));

        return resumes ? type : null;
    }

    /// <summary>
    /// A property's name, or null when it holds half of a surrogate pair. Such text parses, and
    /// reading it as a string throws.
    /// </summary>
    private static string? NameOf(System.Text.Json.JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A string value's text, or null when it is not a string or holds half of a surrogate pair.</summary>
    private static string? TextOf(System.Text.Json.JsonElement value)
    {
        if (value.ValueKind != System.Text.Json.JsonValueKind.String) return null;

        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// A workflow started only by a clock has no entry. A Wait on EntryState, EntryField or ActionLink with no Target would
    /// park on nothing and wait to its deadline, so it is refused here. A workflow with another event
    /// as well is left to the run, which refuses it for a run that has no entry.
    /// </summary>
    private static void RefuseWaitWithoutEntry(WorkflowDefinition workflow, WorkflowValidationResult result)
    {
        var events = WorkflowTriggers.Events(workflow);
        if (events.Count == 0 || !events.All(e => string.Equals(e, WorkflowEvents.Schedule, StringComparison.Ordinal))) return;

        for (var i = 0; i < workflow.Actions.Count; i++)
        {
            var action = workflow.Actions[i];
            if (action?.Type != "Wait" || action.Parameters is null) continue;

            var target = action.Parameters.GetValueOrDefault("Target");
            var until = action.Parameters.GetValueOrDefault("Until")?.Trim();
            if (until is EntryStateWaitTrigger.KindName or EntryFieldWaitTrigger.KindName or ActionLinkWaitTrigger.KindName
                && (string.IsNullOrWhiteSpace(target) || string.Equals(target.Trim(), "subject", StringComparison.OrdinalIgnoreCase)))
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"actions[{i}].parameters.Target",
                    Message = $"A workflow on a schedule has no entry, so a Wait on {until} has to name one in Target"
                });
                result.IsValid = false;
            }
        }
    }

    /// <summary>The most characters an action label holds.</summary>
    internal const int MaxLabelLength = 80;

    /// <summary>
    /// A label is plain text a console shows as it is: bounded, not blank, with no angle brackets and
    /// no control characters, so it cannot carry markup into a page that forgets to escape it.
    /// </summary>
    private static void ValidateLabel(string? label, string fieldPrefix, WorkflowValidationResult result)
    {
        if (label is null)
        {
            return;
        }

        string? problem = null;
        if (string.IsNullOrWhiteSpace(label))
        {
            problem = "A label is text, or left out";
        }
        else if (label.Length > MaxLabelLength)
        {
            problem = $"A label is at most {MaxLabelLength} characters";
        }
        else if (label.AsSpan().IndexOfAny('<', '>') >= 0 || PlainText.HasUnsafe(label))
        {
            problem = "A label is plain text, with no markup, control, format or separator characters";
        }

        if (problem is null)
        {
            return;
        }

        result.Errors.Add(new ValidationError { Field = $"{fieldPrefix}.label", Message = problem });
        result.IsValid = false;
    }

    private static void ValidateCapture(List<string>? capture, string fieldPrefix, WorkflowValidationResult result)
    {
        if (capture is null)
        {
            return;
        }

        if (capture.Count > ActionOutputs.MaxCaptured)
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{fieldPrefix}.capture",
                Message = $"An action keeps at most {ActionOutputs.MaxCaptured} outputs"
            });
            result.IsValid = false;
        }

        for (var c = 0; c < capture.Count; c++)
        {
            if (!ActionOutputs.IsValidName(capture[c]))
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"{fieldPrefix}.capture[{c}]",
                    Message = $"An output name is letters, digits and underscores, at most {ActionOutputs.MaxNameLength} characters"
                });
                result.IsValid = false;
            }
            else if (capture.IndexOf(capture[c]) < c)
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"{fieldPrefix}.capture[{c}]",
                    Message = $"'{capture[c]}' is listed twice"
                });
                result.IsValid = false;
            }
        }
    }

    private void ValidateActionAt(WorkflowAction action, int index, WorkflowValidationResult result)
    {
        var fieldPrefix = $"actions[{index}]";
        if (action is null)
        {
            result.Errors.Add(new ValidationError { Field = fieldPrefix, Message = "Action is required" });
            result.IsValid = false;
            return;
        }

        ValidateAction(action, fieldPrefix, result);
        ValidateLabel(action?.Label, fieldPrefix, result);

        if (action?.Compensate is not { } undo)
        {
            return;
        }

        var undoPrefix = $"{fieldPrefix}.compensate";
        if (undo.Type is "Wait" or "Decision")
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{undoPrefix}.type",
                Message = $"A compensation runs once and cannot wait, so it cannot be a {undo.Type}"
            });
            result.IsValid = false;
            return;
        }

        if (CallbackAttempts.NamesResumeOn(undo.Type, undo.Parameters))
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{undoPrefix}.parameters.{CallbackAttempts.ResumeOnParameter}",
                Message = "A compensation runs once and cannot wait, so it cannot resume on a callback"
            });
            result.IsValid = false;
            return;
        }

        if (string.Equals(undo.Type, "Conditional", StringComparison.Ordinal))
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{undoPrefix}.type",
                Message = "A compensation is one action, so it cannot be a Conditional"
            });
            result.IsValid = false;
            return;
        }

        // Checked as an action of its own: a registered type, its required parameters, a signed
        // webhook on https. It has no capture, policy or compensation of its own to check.
        ValidateAction(new WorkflowAction { Type = undo.Type, Parameters = undo.Parameters ?? [] }, undoPrefix, result);
    }

    private void ValidateAction(WorkflowAction action, string fieldPrefix, WorkflowValidationResult result)
    {
        if (!RefuseUnregisteredType(action.Type, fieldPrefix, result))
        {
            return;
        }

        // A number is accepted wherever a name is, so a value that names no policy can arrive. It
        // would be stored and then read as neither, which here means the chain is not stopped.
        if (action.OnFailure is { } policy && !Enum.IsDefined(policy))
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{fieldPrefix}.onFailure",
                Message = $"onFailure must be one of: {string.Join(", ", Enum.GetNames<WorkflowFailurePolicy>())}"
            });
            result.IsValid = false;
        }

        RefuseChildPolicies(action, fieldPrefix, result);

        ValidateCapture(action.Capture, fieldPrefix, result);

        // A warning and not a refusal: a workflow saved before the cap must still save. The runner
        // sends a parameter past it as written, so the warning says so now rather than at the run.
        // A Conditional's branch holds its children's parameters, so the cap bounds them too.
        foreach (var (name, value) in action.Parameters ?? [])
        {
            if (value is { Length: > TemplateExpression.MaxTemplateLength })
            {
                result.Warnings.Add(new ValidationError
                {
                    Field = $"{fieldPrefix}.parameters.{name}",
                    Message = $"Parameter '{name}' is {value.Length} characters long. Past {TemplateExpression.MaxTemplateLength} "
                            + "its placeholders are not resolved, so it is sent as written."
                });
            }
        }

        // An email that names a template takes its subject and body from it, so it needs neither,
        // and one that also writes them is refused: which of the two is sent would be a guess.
        var namesTemplate = string.Equals(action.Type, "Email", StringComparison.Ordinal)
            && action.Parameters.TryGetValue(EmailTemplateRenderer.TemplateParameter, out var template)
            && !string.IsNullOrWhiteSpace(template);

        if (namesTemplate
            && (!string.IsNullOrWhiteSpace(action.Parameters.GetValueOrDefault("Subject"))
                || !string.IsNullOrWhiteSpace(action.Parameters.GetValueOrDefault("Body"))))
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{fieldPrefix}.parameters.{EmailTemplateRenderer.TemplateParameter}",
                Message = "Name a Template or write a Subject and Body, not both"
            });
            result.IsValid = false;
        }

        // Validate required parameters
        var metadata = _pluginRegistry.GetActionMetadata(action.Type);
        if (metadata != null && metadata.RequiredParameters.Any())
        {
            foreach (var requiredParam in metadata.RequiredParameters)
            {
                if (namesTemplate && requiredParam is "Subject" or "Body")
                {
                    continue;
                }

                if (action.Type == "Webhook" && requiredParam == "Url"
                    && !string.IsNullOrWhiteSpace(action.Parameters.GetValueOrDefault(WebhookAction.ConnectorParameter)))
                {
                    continue;
                }

                if (!action.Parameters.ContainsKey(requiredParam) ||
                    string.IsNullOrWhiteSpace(action.Parameters[requiredParam]))
                {
                    result.Errors.Add(new ValidationError
                    {
                        Field = $"{fieldPrefix}.parameters.{requiredParam}",
                        Message = $"Required parameter '{requiredParam}' is missing or empty"
                    });
                    result.IsValid = false;
                }
            }
        }

        ValidateActionParameters(action, fieldPrefix, result);
    }

    private void ValidateActionParameters(WorkflowAction action, string fieldPrefix, WorkflowValidationResult result)
    {
        ValidateWebhookParameters(action, fieldPrefix, result);
        ValidateCreateEntryParameters(action, fieldPrefix, result);
        ValidateWaitParameters(action, fieldPrefix, result);
        ValidateCallbackParameters(action, fieldPrefix, result);
        ValidateDecisionParameters(action, fieldPrefix, result);
    }

    /// <summary>
    /// A Decision's timeout, options (2 to 8, each an id and a label within bounds), exactly one
    /// assignee and a branch for no option that does not exist. Missing parameters are reported with the
    /// required ones.
    /// </summary>
    private static void ValidateDecisionParameters(WorkflowAction action, string fieldPrefix, WorkflowValidationResult result)
    {
        if (action.Type != "Decision") return;

        foreach (var (parameter, message) in DecisionRules.Problems(action.Parameters ?? []))
        {
            result.Errors.Add(new ValidationError { Field = $"{fieldPrefix}.parameters.{parameter}", Message = message });
            result.IsValid = false;
        }
    }

    /// <summary>
    /// A Request, Webhook or Publish that resumes on a callback names <c>ResumeOn: callback</c> and a <c>Timeout</c>
    /// within the bound a Wait's is. <c>Timeout</c> and <c>OnTimeout</c> mean nothing without it, so they
    /// are refused.
    /// </summary>
    private static void ValidateCallbackParameters(WorkflowAction action, string fieldPrefix, WorkflowValidationResult result)
    {
        if (!CallbackAttempts.CanResumeOnCallback(action.Type)) return;

        var parameters = action.Parameters ?? [];
        var resumeOn = CallbackAttempts.Option(parameters, CallbackAttempts.ResumeOnParameter);

        if (string.IsNullOrWhiteSpace(resumeOn))
        {
            foreach (var name in new[] { CallbackAttempts.TimeoutParameter, CallbackAttempts.OnTimeoutParameter })
            {
                if (string.IsNullOrWhiteSpace(CallbackAttempts.Option(parameters, name))) continue;

                result.Errors.Add(new ValidationError { Field = $"{fieldPrefix}.parameters.{name}", Message = $"{name} applies only to a {action.Type} with ResumeOn set to callback" });
                result.IsValid = false;
            }

            return;
        }

        if (!CallbackAttempts.WantsCallback(action.Type, parameters))
        {
            result.Errors.Add(new ValidationError { Field = $"{fieldPrefix}.parameters.{CallbackAttempts.ResumeOnParameter}", Message = $"ResumeOn must be '{CallbackAttempts.CallbackValue}'" });
            result.IsValid = false;
            return;
        }

        if (!WorkflowWaitLimits.TryParseTimeout(CallbackAttempts.Option(parameters, CallbackAttempts.TimeoutParameter), out _, out var problem))
        {
            result.Errors.Add(new ValidationError { Field = $"{fieldPrefix}.parameters.{CallbackAttempts.TimeoutParameter}", Message = problem! });
            result.IsValid = false;
        }
    }

    /// <summary>
    /// A Wait's timeout is a whole number and m, h or d within the bound, <c>Until</c> names a trigger
    /// that is registered, and the trigger refuses what it cannot wait on. Missing parameters are
    /// reported with the required ones.
    /// </summary>
    private void ValidateWaitParameters(WorkflowAction action, string fieldPrefix, WorkflowValidationResult result)
    {
        if (action.Type != "Wait") return;

        var parameters = action.Parameters ?? [];

        if (parameters.GetValueOrDefault(barakoCMS.Features.Workflows.Actions.WaitAction.TimeoutParameter) is { } timeout
            && !string.IsNullOrWhiteSpace(timeout)
            && !WorkflowWaitLimits.TryParseTimeout(timeout, out _, out var problem))
        {
            result.Errors.Add(new ValidationError { Field = $"{fieldPrefix}.parameters.{barakoCMS.Features.Workflows.Actions.WaitAction.TimeoutParameter}", Message = problem! });
            result.IsValid = false;
        }

        if (parameters.GetValueOrDefault(barakoCMS.Features.Workflows.Actions.WaitAction.UntilParameter) is not { } until || string.IsNullOrWhiteSpace(until)) return;

        var trigger = _waitTriggers.FirstOrDefault(t => string.Equals(t.Kind, until.Trim(), StringComparison.Ordinal));
        var errors = trigger is null
            ? [$"Until must be one of: {string.Join(", ", _waitTriggers.Select(t => t.Kind).Order(StringComparer.Ordinal))}"]
            : trigger.Validate(parameters);

        foreach (var message in errors)
        {
            result.Errors.Add(new ValidationError { Field = $"{fieldPrefix}.parameters.{barakoCMS.Features.Workflows.Actions.WaitAction.UntilParameter}", Message = message });
            result.IsValid = false;
        }
    }

    private static void ValidateCreateEntryParameters(WorkflowAction action, string fieldPrefix, WorkflowValidationResult result)
    {
        if (action.Type != "CreateEntry") return;

        if (!CreateEntryAction.IsSkipIfExistsValue(action.Parameters.GetValueOrDefault(CreateEntryAction.SkipIfExistsParameter)))
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{fieldPrefix}.parameters.{CreateEntryAction.SkipIfExistsParameter}",
                Message = $"{CreateEntryAction.SkipIfExistsParameter} must be true or false"
            });
            result.IsValid = false;
        }
    }

    private void ValidateWebhookParameters(WorkflowAction action, string fieldPrefix, WorkflowValidationResult result)
    {
        if (action.Type is not ("Webhook" or "Publish")) return;

        if (action.Type == "Webhook" && !string.IsNullOrWhiteSpace(action.Parameters.GetValueOrDefault(WebhookAction.ConnectorParameter)))
        {
            if (!string.IsNullOrWhiteSpace(action.Parameters.GetValueOrDefault("Url")) || WebhookSigning.HasSecret(action.Parameters))
            {
                result.Errors.Add(new ValidationError
                {
                    Field = $"{fieldPrefix}.parameters.{WebhookAction.ConnectorParameter}",
                    Message = "Name a Connector or a Url and Secret, not both"
                });
                result.IsValid = false;
            }

            return;
        }

        var carriesCallback = CallbackAttempts.WantsCallback(action.Type, action.Parameters);
        if (WebhookSigning.IsInsecureSignedUrl(action.Parameters.GetValueOrDefault("Url"), action.Parameters, _allowInsecureSignedUrls, carriesCallback))
        {
            result.Errors.Add(new ValidationError
            {
                Field = $"{fieldPrefix}.parameters.Url",
                Message = WebhookSigning.InsecureReason(carriesCallback)
            });
            result.IsValid = false;
        }
    }
}
