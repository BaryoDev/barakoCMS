namespace barakoCMS.Features.Workflows;

/// <summary>
/// Contract for workflow action plugins.
/// Implement this interface to create custom actions (e.g., Webhook, Slack, Discord).
/// </summary>
public interface IWorkflowAction
{
    /// <summary>
    /// The unique type identifier for this action (e.g., "Email", "SMS", "Webhook").
    /// Must match the <see cref="Models.WorkflowAction.Type"/> in workflow definitions.
    /// </summary>
    string Type { get; }

    /// <summary>
    /// Execute the action and report whether it did what it was configured to do.
    /// </summary>
    /// <param name="parameters">Action-specific parameters from the workflow definition.</param>
    /// <param name="content">The content that triggered the workflow.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome the runner records against the workflow run.</returns>
    /// <remarks>
    /// There is no default: an action must implement it. An action reports a failure that is an
    /// expected outcome with <see cref="WorkflowActionResult.Failure(string)"/> and a defect by
    /// throwing, which the runner records.
    ///
    /// The <c>TriggerEvent</c> parameter names the trigger that fired. When it is <c>Deleted</c> the
    /// entry has been erased: <paramref name="content"/> carries its <c>Id</c> and <c>ContentType</c>
    /// and nothing else. Every other member is a default and not a stored value, so do not send or
    /// store its status, sensitivity, data or timestamps.
    /// </remarks>
    Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Models.Content content, CancellationToken ct);

    /// <summary>
    /// Execute the action with everything the runner knows about the run, including what the
    /// actions before it produced.
    /// </summary>
    /// <param name="context">The resolved parameters, the content, the trigger and the earlier outputs.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, with any outputs the action produced.</returns>
    /// <remarks>
    /// The runner calls this one. The default implementation calls
    /// <see cref="RunAsync(Dictionary{string, string}, Models.Content, CancellationToken)"/> with the
    /// context's parameters and content, so an action written before it existed keeps working
    /// unchanged. Override this to read <see cref="WorkflowContext.Outputs"/>, or to return outputs
    /// with <see cref="WorkflowActionResult.Success(IReadOnlyDictionary{string, string})"/> knowing
    /// which run you are in.
    /// </remarks>
    Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct) =>
        RunAsync(context.Parameters, context.Content, ct);

    /// <summary>
    /// Whether the action passes the <c>IdempotencyKey</c> on or derives its own ids from it, so it
    /// can be run again after the node that ran it stopped responding.
    /// </summary>
    /// <remarks>
    /// False by default. An attempt whose lease ran out may have done its work, and the runner
    /// records it as unknown rather than run it again unless this is true. Return true only when the
    /// action does one of those two things. It does not promise the repeat is harmless: a receiver
    /// that ignores the key may still act twice.
    /// </remarks>
    bool HonoursIdempotencyKey => false;

    /// <summary>
    /// Whether the action may run in a configuration test, which runs workflows in a scratch tenant
    /// before a configuration change applies.
    /// </summary>
    /// <remarks>
    /// False by default, so an action written before this member existed is not run in a test: the
    /// step is recorded as skipped, with a reason that names the action, and the steps after it go on.
    /// Return true only when everything the action does stays behind what a test run captures: the
    /// email and SMS services, the connector sender, the file store, an <c>HttpClient</c> made by
    /// <c>IHttpClientFactory</c>, or <see cref="barakoCMS.Core.Interfaces.IOutboundCapture"/>, which an action
    /// asks before it sends from its own code. An action that opens a socket, builds its own
    /// <c>HttpClient</c> or calls a vendor SDK is not covered and must leave this false, or ask
    /// <see cref="barakoCMS.Core.Interfaces.IOutboundCapture.Active"/> and record in place of sending.
    /// </remarks>
    bool SafeInConfigTest => false;
}
