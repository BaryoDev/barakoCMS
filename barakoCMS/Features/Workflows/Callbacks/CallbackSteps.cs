using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Models;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows.Callbacks;

/// <summary>
/// What every step type that resumes on a callback does the same way: refuses to run outside a run,
/// builds the wait it parks on, and finishes once the callback or the deadline has ended the wait.
/// </summary>
internal static class CallbackSteps
{
    /// <summary>What a step that resumes on a callback says when it is run outside a run's own steps.</summary>
    public static string OnlyInARun(string type) =>
        $"A {type} that resumes on a callback runs only as a step of a run, not inside another step or for a collection sync.";

    /// <summary>The wait of a step that sent its request and now waits for the callback.</summary>
    public static WorkflowWait WaitFor(CallbackHandoff handoff) => new()
    {
        Kind = WorkflowWait.CallbackKind,
        Key = handoff.Hash,
        Description = "A callback from the service this step sent its request to.",
        Deadline = handoff.ExpiresAt,
    };

    /// <summary>
    /// The refusal for a step called without its run, which cannot be parked, or null when the step names
    /// no <c>ResumeOn</c> and runs inline as it always has.
    /// </summary>
    public static WorkflowActionResult? RefuseOutsideARun(string type, IReadOnlyDictionary<string, string> parameters) =>
        CallbackAttempts.NamesResumeOn(type, parameters)
            ? WorkflowActionResult.PermanentFailure(OnlyInARun(type))
            : null;

    /// <summary>
    /// For a step that names <c>ResumeOn</c> and is called with its run: the result when it is not to send,
    /// which is a bad <c>ResumeOn</c>, the second half of a step that waited, or a call with no address to
    /// send. Null when the step is to send to the address in <see cref="WorkflowContext.Callback"/>.
    /// </summary>
    public static async Task<WorkflowActionResult?> PrepareToSendAsync(
        string type, WorkflowContext context, IServiceProvider? services, CancellationToken ct)
    {
        if (!CallbackAttempts.WantsCallback(type, context.Parameters))
        {
            return WorkflowActionResult.PermanentFailure($"{CallbackAttempts.ResumeOnParameter} must be '{CallbackAttempts.CallbackValue}'.");
        }

        if (context.Resumed is { } why)
        {
            return await FinishAsync(context, why, services, ct);
        }

        return context.Callback is null ? WorkflowActionResult.PermanentFailure(OnlyInARun(type)) : null;
    }

    /// <summary>The second half of a step that waited: the callback's values, or what the deadline asks for.</summary>
    public static async Task<WorkflowActionResult> FinishAsync(
        WorkflowContext context, WorkflowResume why, IServiceProvider? services, CancellationToken ct)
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
}
