using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Sends a configured request through a configured connector, so an integration is described rather
/// than written.
/// </summary>
/// <remarks>
/// The whole configuration surface in a workflow definition is one parameter:
/// <c>{ "Type": "Request", "Parameters": { "Request": "post-to-facebook" } }</c>. Everything else
/// lives on the request and the connector, where each can be tested on its own.
///
/// This implements <c>RunAsync</c>, which is the point of #224: a
/// provider answering 401, a template naming a Sensitive field, a connector that was deleted, are
/// all expected outcomes of a configured action rather than defects, and the run record has to be
/// able to say which happened.
///
/// A step with <c>ResumeOn: callback</c> sends, parks, and resumes when the outside service posts to the
/// one-time address the runner minted for the send. The request's <c>{{callback.url}}</c> and
/// <c>{{callback.id}}</c> holes carry it. The outputs the request declares are read from the callback's
/// body, not from the answer to the send. <c>Timeout</c> says how long to wait and <c>OnTimeout</c>, a
/// list of child actions as on a Wait step, runs when it passes first. A step without <c>ResumeOn</c> sends
/// and finishes inline, as it always has.
/// </remarks>
[barakoCMS.Infrastructure.Attributes.WorkflowActionMetadata(
    Description = "Send a configured request through a configured connector",
    Group = barakoCMS.Infrastructure.Attributes.WorkflowActionGroup.Delivery,
    RequiredParameters = new[] { "Request" },
    OptionalParameters = new[] { "ResumeOn", "Timeout", "OnTimeout" },
    SelfResolvedParameters = new[] { "OnTimeout" },
    ExampleJson = @"{""Type"":""Request"",""Parameters"":{""Request"":""post-to-facebook""}}"
)]
internal sealed class RequestAction(
    IQuerySession session,
    IRequestComposer composer,
    IConnectorSender sender,
    ILogger<RequestAction> logger,
    IServiceProvider? services = null) : IWorkflowAction
{
    public string Type => "Request";

    public bool HonoursIdempotencyKey => true;

    /// <summary>What a step that resumes on a callback says when it is run outside a run's own steps.</summary>
    internal const string OnlyInARun =
        "A Request that resumes on a callback runs only as a step of a run, not inside another step or for a collection sync.";

    public Task<WorkflowActionResult> RunAsync(
        Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct) =>
        CallbackAttempts.NamesResumeOn(Type, parameters)
            ? Task.FromResult(WorkflowActionResult.PermanentFailure(OnlyInARun))
            : SendAsync(parameters, content, null, ct);

    public async Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct)
    {
        var parameters = context.Parameters;

        if (!CallbackAttempts.NamesResumeOn(Type, parameters))
        {
            return await SendAsync(parameters, context.Content, null, ct);
        }

        if (!CallbackAttempts.WantsCallback(Type, parameters))
        {
            return WorkflowActionResult.PermanentFailure($"{CallbackAttempts.ResumeOnParameter} must be '{CallbackAttempts.CallbackValue}'.");
        }

        if (context.Resumed is { } why)
        {
            return await FinishAsync(context, why, ct);
        }

        return context.Callback is { } handoff
            ? await SendAsync(parameters, context.Content, handoff, ct)
            : WorkflowActionResult.PermanentFailure(OnlyInARun);
    }

    private async Task<WorkflowActionResult> SendAsync(
        Dictionary<string, string> parameters, barakoCMS.Models.Content content, CallbackHandoff? handoff, CancellationToken ct)
    {
        var slug = parameters.GetValueOrDefault("Request");
        if (string.IsNullOrWhiteSpace(slug))
        {
            return WorkflowActionResult.Failure("No 'Request' parameter names a request definition.");
        }

        var (definition, connector, problem) = await LoadAsync(slug, ct);
        if (problem is not null)
        {
            return WorkflowActionResult.Failure(problem);
        }

        // Present when the runner queued this attempt (WorkflowRunner.cs sets it on every action's
        // parameters), absent when this action was invoked some other way. Passed through unchanged:
        // WebhookAction sends the same runner-supplied value verbatim, and the two paths have to
        // agree for a receiver comparing them to see one call rather than two.
        parameters.TryGetValue("IdempotencyKey", out var idempotencyKey);

        var composed = await ComposeAsync(definition!, connector!, content, idempotencyKey, handoff, ct);
        if (composed is null)
        {
            return WorkflowActionResult.PermanentFailure("The request composer in use cannot compose a callback address.");
        }

        // The sender this host registers also writes the delivery row, for a refusal too, since
        // "did it fire" is asked of a request that was never sent as often as of one that was. A
        // sender a host put in its place is not asked to send a request that was refused.
        var recording = sender as IConnectorDeliverySender;
        // A step that waits for a callback reads the outputs from the callback's body, not from the answer.
        var capture = handoff is null ? ResponseCapture.From(definition!) : null;
        var delivery = ConnectorDeliveryContext.From(slug, parameters) with
        {
            Capture = capture,
            Secrets = handoff is null ? null : [handoff.Id, handoff.Url],
        };

        if (!composed.Ok)
        {
            logger.LogWarning("Request '{Slug}' was refused before sending: {Reason}", slug, composed.Refusal);

            if (recording is not null)
            {
                await recording.SendAsync(connector!, composed, definition!.Success, definition.SuccessJsonPath, delivery, ct);
            }

            return WorkflowActionResult.Failure(composed.Refusal!);
        }

        if (capture is not null && recording is null)
        {
            // Refused before the call. A sender that cannot hand the answer back would make the
            // call and then drop the values the step was configured to keep.
            return WorkflowActionResult.PermanentFailure(
                $"Request '{slug}' keeps outputs from the response, and the connector sender in use cannot return them.");
        }

        var result = recording is not null
            ? await recording.SendAsync(connector!, composed, definition!.Success, definition.SuccessJsonPath, delivery, ct)
            : await sender.SendAsync(connector!, composed, definition!.Success, definition.SuccessJsonPath, ct);

        var outcome = ToActionResult(slug, capture, result);

        return handoff is not null && outcome.Succeeded ? WorkflowActionResult.Park(WaitFor(handoff)) : outcome;
    }

    /// <summary>The wait of a step that sent its request and now waits for the callback.</summary>
    private static WorkflowWait WaitFor(CallbackHandoff handoff) => new()
    {
        Kind = WorkflowWait.CallbackKind,
        Key = handoff.Hash,
        Description = "A callback from the service this step sent its request to.",
        Deadline = handoff.ExpiresAt,
    };

    /// <summary>The request as composed, or null when a callback address is wanted and the composer cannot place one.</summary>
    private async Task<ComposedRequest?> ComposeAsync(
        RequestDefinition definition, Connector connector, barakoCMS.Models.Content content, string? idempotencyKey,
        CallbackHandoff? handoff, CancellationToken ct) =>
        handoff is null
            ? await composer.ComposeAsync(definition, connector, content, idempotencyKey, ct)
            : composer is ICallbackRequestComposer withCallback
                ? await withCallback.ComposeAsync(definition, connector, content, idempotencyKey, handoff, ct)
                : null;

    /// <summary>The second half of a step that waited: the callback's values, or what the deadline asks for.</summary>
    private async Task<WorkflowActionResult> FinishAsync(WorkflowContext context, WorkflowResume why, CancellationToken ct)
    {
        if (why == WorkflowResume.ConditionMet)
        {
            return context.Wait?.Received is { Count: > 0 } received
                ? WorkflowActionResult.Success(received)
                : WorkflowActionResult.Success();
        }

        var branch = CallbackAttempts.Option(context.Parameters, CallbackAttempts.OnTimeoutParameter);
        if (string.IsNullOrWhiteSpace(branch))
        {
            return WorkflowActionResult.PermanentFailure("The callback did not arrive before the deadline.");
        }

        if (services is null)
        {
            return WorkflowActionResult.PermanentFailure("The OnTimeout steps cannot run here.");
        }

        var conditional = new ConditionalAction(services, services.GetRequiredService<ILogger<ConditionalAction>>());
        var ran = await conditional.RunBranchAsync(
            context.Parameters, context.Content, ConditionalAction.TimeoutBranch, branch, context, ct);

        return ran.Succeeded
            ? WorkflowActionResult.Success() with { Note = $"The callback did not arrive before the deadline. {ran.Note}".Trim() }
            : ran;
    }

    private static WorkflowActionResult ToActionResult(string slug, ResponseCapture? capture, ConnectorCallResult result)
    {
        if (!result.Succeeded)
        {
            var message = $"Request '{slug}': {result.Error ?? result.Describe()}";

            // The provider answered and the call counted as sent, so the same call would fail the
            // same way. Retrying would spend a second call on the provider for nothing.
            return result.OutputsFailed
                ? WorkflowActionResult.PermanentFailure(message)
                : WorkflowActionResult.Failure(message);
        }

        if (capture is not null && !capture.Paths.Keys.All(name => result.Outputs?.ContainsKey(name) == true))
        {
            // A sender that says it worked but did not hand back what was asked for. Storing
            // nothing would look like a step that kept its values.
            return WorkflowActionResult.PermanentFailure(
                $"Request '{slug}' keeps outputs from the response, and the sender did not return all of them.");
        }

        return result.Outputs is { Count: > 0 }
            ? WorkflowActionResult.Success(result.Outputs)
            : WorkflowActionResult.Success();
    }

    private async Task<(RequestDefinition? Definition, Connector? Connector, string? Problem)> LoadAsync(
        string slug, CancellationToken ct)
    {
        var definition = await session.Query<RequestDefinition>().Live()
            .FirstOrDefaultAsync(r => r.Slug == slug, ct);

        if (definition is null)
        {
            return (null, null, $"No request definition with the slug '{slug}'.");
        }

        var connector = await session.Query<Connector>().Live()
            .FirstOrDefaultAsync(c => c.Slug == definition.ConnectorSlug, ct);

        if (connector is null)
        {
            // Named, because a connector deleted out from under a workflow turns every run into a
            // failure whose message otherwise says nothing about which piece went missing.
            return (definition, null, $"Request '{slug}' names connector '{definition.ConnectorSlug}', which does not exist.");
        }

        return connector.Enabled
            ? (definition, connector, null)
            : (definition, connector, $"Connector '{connector.Slug}' is disabled.");
    }
}
