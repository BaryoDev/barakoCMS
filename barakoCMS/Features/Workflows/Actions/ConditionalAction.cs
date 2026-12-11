using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Workflow action plugin for conditional logic (if/then/else).
/// Evaluates a condition and executes different action sets based on the result.
/// </summary>
[WorkflowActionMetadata(
    Description = "Conditional if/then/else logic for workflows",
    Group = WorkflowActionGroup.Flow,
    RequiredParameters = new[] { "Condition", "ThenActions" },
    OptionalParameters = new[] { "ElseActions" },
    ExampleJson = @"{""Type"":""Conditional"",""Parameters"":{""Condition"":""{{status}} == Published"",""ThenActions"":""[{\""Type\"":\""Email\"",\""Parameters\"":{\""To\"":\""admin@example.com\""}}]""}}"
)]
internal class ConditionalAction : IWorkflowAction
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ConditionalAction> _logger;

    /// <summary>
    /// Creates a new ConditionalAction.
    /// </summary>
    public ConditionalAction(IServiceProvider serviceProvider, ILogger<ConditionalAction> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Type => "Conditional";

    public bool SafeInConfigTest => true;

    /// <inheritdoc />
    /// <remarks>
    /// Before this (#572), a failing child was logged and dropped: the conditional reported success
    /// even when a branch did nothing it was configured to do. Every child now feeds into the result
    /// this returns, so a swallowed failure cannot happen again.
    ///
    /// Children still run inline with no attempt record and no idempotency key of their own (that is
    /// the reshape #572 defers to 4.1), which bounds what "retryable" can safely mean here: retrying
    /// this action re-runs every child from the top, including ones that already had their effect. So
    /// a retry is only offered when nothing has succeeded yet; the moment one child has succeeded
    /// alongside a failing one, this reports <see cref="WorkflowActionResult.PermanentFailure"/> so the
    /// runner does not resend what the earlier child already sent.
    /// </remarks>
    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct) =>
        RunBranchAsync(parameters, content, NoOutputs, null, ct);

    /// <summary>The runner's entry, so the condition can read what the steps before it kept as <c>actions.N.name</c>.</summary>
    public Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct) =>
        RunBranchAsync(context.Parameters, context.Content, context.Outputs, context, ct);

    private static readonly IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> NoOutputs =
        new Dictionary<int, IReadOnlyDictionary<string, string>>();

    private async Task<WorkflowActionResult> RunBranchAsync(
        Dictionary<string, string> parameters,
        barakoCMS.Models.Content content,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> outputs,
        WorkflowContext? parent,
        CancellationToken ct)
    {
        var condition = parameters.GetValueOrDefault("Condition");
        var thenActionsJson = parameters.GetValueOrDefault("ThenActions");
        var elseActionsJson = parameters.GetValueOrDefault("ElseActions");

        if (string.IsNullOrEmpty(condition))
        {
            return WorkflowActionResult.PermanentFailure("Conditional action is missing its 'Condition' parameter.");
        }

        if (content is ErasedContent && ConditionExpression.ReadsTheEntry(condition))
        {
            return WorkflowActionResult.PermanentFailure(
                "The entry was erased, so a condition on its status or data cannot be evaluated.");
        }

        var verdict = await EvaluateConditionAsync(condition, content, outputs, ct);
        var result = await RunSelectedAsync(
            parameters, content, verdict.Result ? ThenBranch : ElseBranch, verdict.Result ? thenActionsJson : elseActionsJson, parent, ct);

        // The note says why a condition that could not be evaluated is false. It holds no value.
        return verdict.Note is null ? result : result with { Note = string.Join(" ", new[] { verdict.Note, result.Note }.Where(n => !string.IsNullOrEmpty(n))) };
    }

    /// <summary>A branch of child actions: what it is called in messages and which parameter holds it.</summary>
    internal sealed record Branch(string Label, string Parameter);

    internal static readonly Branch ThenBranch = new("then", "ThenActions");
    internal static readonly Branch ElseBranch = new("else", "ElseActions");

    /// <summary>The branch a Wait step takes when its deadline passes first.</summary>
    internal static readonly Branch TimeoutBranch = new("timeout", "OnTimeout");

    /// <summary>Runs one branch of children inline, as a Conditional does for the one it selected.</summary>
    internal Task<WorkflowActionResult> RunBranchAsync(
        Dictionary<string, string> parameters, barakoCMS.Models.Content content, Branch branch, string? actions,
        WorkflowContext? parent, CancellationToken ct) =>
        RunSelectedAsync(parameters, content, branch, actions, parent, ct);

    private async Task<WorkflowActionResult> RunSelectedAsync(
        Dictionary<string, string> parameters,
        barakoCMS.Models.Content content,
        Branch branch,
        string? actionsToExecute,
        WorkflowContext? parent,
        CancellationToken ct)
    {

        if (string.IsNullOrEmpty(actionsToExecute))
        {
            _logger.LogInformation(
                "Conditional took the {Branch} branch but no actions are defined for it",
                branch.Label);
            return WorkflowActionResult.Success();
        }

        List<ChildAction>? actions;
        try
        {
            actions = JsonSerializer.Deserialize<List<ChildAction>>(actionsToExecute);
        }
        catch (JsonException)
        {
            // A malformed action list is a configuration problem, not a transient one: the JSON does
            // not become valid on the next attempt.
            return WorkflowActionResult.PermanentFailure(
                $"The '{branch.Parameter}' parameter is not valid JSON.");
        }

        // Saving and reading skip a branch they cannot read the same way this does, so its
        // credentials were never encrypted. Running it would use them as stored. Before the empty
        // check, since the literal null deserialises to no list at all and is not a readable branch.
        if (!WebhookSigning.IsReadableBranch(actionsToExecute))
        {
            return WorkflowActionResult.PermanentFailure(
                WebhookSigning.UnreadableBranchReason(branch.Parameter));
        }

        if (actions == null || actions.Count == 0)
        {
            return WorkflowActionResult.Success();
        }

        await using var availableActions = WorkflowActionSet.Build(_serviceProvider, _logger);
        if (availableActions.Actions == null)
        {
            return WorkflowActionResult.PermanentFailure("No workflow actions are registered, so the conditional's children could not run.");
        }

        var tally = new Tally();
        foreach (var childAction in actions)
        {
            await RunChildAsync(childAction, availableActions, parameters, content, parent, tally, ct);
        }

        _logger.LogInformation(
            "Conditional action executed {Branch} branch with {Count} actions, {Failed} failed",
            branch.Label, actions.Count, tally.FailedTypes.Count);

        return Summarise(tally, branch.Label, actions.Count);
    }

    /// <summary>What the children of one branch did so far.</summary>
    private sealed class Tally
    {
        public int Succeeded;
        public readonly List<string> FailedTypes = [];
        public readonly List<string> CredentialErrors = [];
        public readonly List<string> NotRunInTest = [];
        public bool AnyPermanentFailure;
    }

    private async Task RunChildAsync(
        ChildAction childAction,
        WorkflowActionSet availableActions,
        Dictionary<string, string> parameters,
        barakoCMS.Models.Content content,
        WorkflowContext? parent,
        Tally tally,
        CancellationToken ct)
    {
        var plugin = availableActions.Find(childAction.Type);
        if (plugin == null && availableActions.NotBuiltError(childAction.Type) is not null)
        {
            // Not permanent: the child that could not be built may be this one, and the runner's
            // attempt limit still ends the retries.
            _logger.LogWarning("Action type {Type} not found while some actions could not be built", childAction.Type);
            tally.FailedTypes.Add(childAction.Type);
            return;
        }

        if (plugin == null)
        {
            _logger.LogWarning("Action type {Type} not found", childAction.Type);
            tally.FailedTypes.Add(childAction.Type);
            tally.AnyPermanentFailure = true;
            return;
        }

        // A child is not a step of its own, so the reason goes on the parent's note and the branch goes on.
        if (ConfigTestGate.SkipReason(_serviceProvider, plugin) is { } notRun)
        {
            tally.NotRunInTest.Add(notRun);
            return;
        }

        // The registered extractor when there is one, so children resolve exactly as top-level
        // actions do. A host that registers none still gets the built-in rules.
        var extractor = _serviceProvider.GetService<ITemplateVariableExtractor>();

        var childParameters = Unprotect(childAction, tally);
        if (childParameters is null)
        {
            return;
        }

        WorkflowActionResult childResult;
        try
        {
            var resolved = ActionParameters.WithTriggerOf(parameters, ResolveChild(extractor, childAction.Type, childParameters, content));
            childResult = parent?.RunAs is null
                ? await plugin.RunAsync(resolved, content, ct)
                : await plugin.RunAsync(ChildContext(parent, resolved, content), ct);
        }
        catch (Exception ex) when (ex is SendOutcomeUnknownException || (ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            throw;
        }
        catch (Exception ex)
        {
            // The child's own exception may carry whatever it was sending (a recipient, a
            // payload), so only its type is kept here. WorkflowRunner.cs stores the exception
            // message too (see #598); this is deliberately stricter, not aligned with that, since
            // this string is stored on the run record and served over the API.
            _logger.LogWarning(ex, "Child action {Type} threw", childAction.Type);
            tally.FailedTypes.Add(childAction.Type);
            return;
        }

        Record(childResult, childAction.Type, tally);
    }

    /// <summary>
    /// What a child of a run that acts as a user is given: the parent's own context with the child's
    /// parameters, so the child acts as that user exactly as the same step would at the top level.
    /// A run that acts as nobody keeps the plain call every child has always had.
    /// </summary>
    private static WorkflowContext ChildContext(
        WorkflowContext parent, Dictionary<string, string> parameters, barakoCMS.Models.Content content) => new()
    {
        Parameters = parameters,
        Content = content,
        TriggerEvent = parent.TriggerEvent,
        EventSequence = parent.EventSequence,
        TenantId = parent.TenantId,
        Outputs = parent.Outputs,
        ProducedFiles = parent.ProducedFiles,
        Ordinal = parent.Ordinal,
        Undoing = parent.Undoing,
        RunAs = parent.RunAs,
    };

    private void Record(WorkflowActionResult childResult, string type, Tally tally)
    {
        // A nested Conditional hands up what it did not run in a test, and only that, so the list is the same at every depth
        // and a real tenant's result is what it always was.
        if (childResult.NotRunInTest is { Length: > 0 } nested)
        {
            tally.NotRunInTest.Add(nested);
        }

        if (childResult.Succeeded)
        {
            tally.Succeeded++;
            return;
        }

        // The child's error is dropped, not relocated: it can hold what the child was trying to
        // send, and neither the run record nor the log is a safe home for text a child action
        // composed. A log aggregator is a different place, not a safer one, same reasoning
        // WebhookAction applies to an HttpRequestException's message.
        _logger.LogWarning("Child action {Type} failed", type);
        tally.FailedTypes.Add(type);
        if (!childResult.Retryable)
        {
            tally.AnyPermanentFailure = true;
        }
    }

    /// <summary>
    /// The same decryption the runner does for a top-level action: every credential but Secret, which
    /// Webhook decrypts itself. A nested Conditional decrypts its own children. Null when a
    /// credential cannot be read, with the failure on the tally.
    /// </summary>
    private Dictionary<string, string>? Unprotect(ChildAction childAction, Tally tally)
    {
        var protector = _serviceProvider.GetService<ISecretProtector>();
        if (protector is null)
        {
            return childAction.Parameters;
        }

        var (unprotected, credentialError) = WebhookSigning.UnprotectCredentials(childAction.Parameters, protector);
        if (credentialError is null)
        {
            return unprotected;
        }

        // The error names the parameter and never holds its value, so unlike a child's
        // own error it is safe on the run record. Permanent: a retry has the same key.
        tally.CredentialErrors.Add($"{childAction.Type}: {credentialError}");
        tally.FailedTypes.Add(childAction.Type);
        tally.AnyPermanentFailure = true;
        return null;
    }

    private static WorkflowActionResult Summarise(Tally tally, string branch, int count)
    {
        var notRun = tally.NotRunInTest.Count == 0 ? null : string.Join(" ", tally.NotRunInTest);
        if (tally.FailedTypes.Count == 0)
        {
            return WorkflowActionResult.Success() with { Note = notRun, NotRunInTest = notRun };
        }

        var names = string.Join(", ", tally.FailedTypes.Distinct());
        var message = tally.FailedTypes.Count == count
            ? $"All {count} child action(s) failed in the {branch} branch: {names}."
            : $"{tally.FailedTypes.Count} of {count} child action(s) failed in the {branch} branch: {names}.";

        if (tally.CredentialErrors.Count > 0)
        {
            message += " " + string.Join(" ", tally.CredentialErrors);
        }

        if (notRun is not null)
        {
            message += " " + notRun;
        }

        // A retry re-runs every child from the top, so it is only safe when nothing has succeeded
        // yet. Once one child has succeeded alongside a failure, retrying would resend what that
        // child already sent, which is its own defect (see the remarks above).
        var failed = tally.Succeeded > 0 || tally.AnyPermanentFailure
            ? WorkflowActionResult.PermanentFailure(message)
            : WorkflowActionResult.Failure(message);
        return failed with { Note = notRun, NotRunInTest = notRun };
    }

    /// <summary>
    /// A child's parameters with their placeholders filled, by the host's extractor when it registers
    /// one, and with the parameters the child's plugin fills in itself left alone.
    /// </summary>
    private Dictionary<string, string> ResolveChild(
        ITemplateVariableExtractor? extractor, string type, Dictionary<string, string> childParameters, barakoCMS.Models.Content content)
    {
        var registry = _serviceProvider.GetService<IWorkflowPluginRegistry>();
        return extractor is null
            ? ActionParameters.Resolve(type, childParameters, content, registry)
            : ActionParameters.Resolve(extractor, type, childParameters, content, registry);
    }

    private async Task<ConditionExpression.Verdict> EvaluateConditionAsync(
        string condition,
        barakoCMS.Models.Content content,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> outputs,
        CancellationToken ct)
    {
        var prepared = ConditionExpression.Prepare(condition, content, outputs);
        var zone = prepared.UsesClock && _serviceProvider.GetService<Marten.IQuerySession>() is { } session
            ? await TemplateVariableExtractor.TenantZoneAsync(session, ct)
            : null;

        var verdict = ConditionExpression.Run(prepared, zone);
        if (verdict.Note is not null)
        {
            _logger.LogWarning("A condition could not be evaluated, so it is false: {Note}", verdict.Note);
        }

        return verdict;
    }

    private class ChildAction
    {
        public string Type { get; set; } = string.Empty;
        public Dictionary<string, string> Parameters { get; set; } = new();
    }
}
