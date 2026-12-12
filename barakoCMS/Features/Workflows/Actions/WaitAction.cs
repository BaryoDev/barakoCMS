using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Models;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Workflow action that parks the run until something happens or a deadline passes.
/// </summary>
/// <remarks>
/// <para>
/// <c>Until</c> names a wait trigger, <c>Timeout</c> says how long to wait at most (a whole number
/// and m, h or d, no more than 30d), and what else the step takes depends on the trigger. Core ships
/// <c>EntryState</c>: <c>State</c> is the lifecycle state, and <c>Target</c> and <c>ContentType</c>
/// name another entry as a Transition step does. It also ships <c>EntryField</c>: <c>Field</c> names a
/// field of the entry and <c>Equals</c> a value it has to hold. Without <c>Equals</c> the step waits
/// for the field to change from what it held when the step began. And it ships <c>ActionLink</c>:
/// <c>Transition</c> names a transition, and the step waits for a link for it to be confirmed after the
/// run began.
/// </para>
/// <para>
/// The first call asks the trigger what to watch. If it already happened the step succeeds at once,
/// otherwise it returns a parked result and the run holds no lease until it is resumed. The runner
/// calls the step again on resume, with the reason in the context. Resumed by the condition it
/// succeeds. Resumed by the deadline it runs the steps in <c>OnTimeout</c>, a JSON list of child
/// actions as a Conditional's branch is, and succeeds when they do. With no <c>OnTimeout</c> it fails,
/// for good, with the timeout as the reason, and the step's <c>onFailure</c> policy decides what
/// happens to the steps after it.
/// </para>
/// <para>
/// A step with <c>OnTimeout</c> children that use credentials is saved and read the way a
/// Conditional's branches are. A Wait cannot be the undo of another step, and one inside a branch
/// cannot park: its caller reads that as a failure.
/// </para>
/// </remarks>
[WorkflowActionMetadata(
    Description = "Waits for an entry to reach a lifecycle state, for one of its fields to change or equal a value, or for an action link for one of its transitions to be confirmed, or for a deadline, then carries on or runs the OnTimeout steps",
    Group = WorkflowActionGroup.Flow,
    RequiredParameters = new[] { "Timeout", "Until" },
    OptionalParameters = new[] { "State", "Field", "Equals", "Transition", "Target", "ContentType", "OnTimeout" },
    SelfResolvedParameters = new[] { "OnTimeout" },
    ExampleJson = @"{""Type"":""Wait"",""Parameters"":{""Until"":""EntryState"",""State"":""Approved"",""Timeout"":""48h"",""OnTimeout"":""[{\""Type\"":\""Email\"",\""Parameters\"":{\""To\"":\""admin@example.com\"",\""Subject\"":\""Still waiting\"",\""Body\"":\""No decision yet.\""}}]""}}")]
internal sealed class WaitAction(IServiceProvider services) : IWorkflowAction
{
    public const string TimeoutParameter = "Timeout";
    public const string UntilParameter = "Until";
    public const string OnTimeoutParameter = "OnTimeout";

    public const string ResultOutput = "result";

    public string Type => "Wait";

    public bool SafeInConfigTest => true;

    /// <summary>
    /// What a run does after this step fails: what the definition says, and Halt for a Wait or a
    /// Decision that does not say, Continue for any other action. A step that timed out or could not wait has not got
    /// what the steps after it were waiting for, so they do not run unless the author says so.
    /// </summary>
    internal static WorkflowFailurePolicy PolicyOf(WorkflowAction action) =>
        action.OnFailure ?? (action.Type is "Wait" or "Decision"
            ? WorkflowFailurePolicy.Halt
            : WorkflowFailurePolicy.Continue);

    /// <inheritdoc />
    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct) =>
        Task.FromResult(WorkflowActionResult.PermanentFailure("A Wait step runs only as a step of a run."));

    /// <inheritdoc />
    public async Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct)
    {
        var parameters = context.Parameters;

        if (!WorkflowWaitLimits.TryParseTimeout(parameters.GetValueOrDefault(TimeoutParameter), out var timeout, out var problem))
        {
            return WorkflowActionResult.PermanentFailure(problem!);
        }

        var kind = parameters.GetValueOrDefault(UntilParameter)?.Trim();
        if (string.IsNullOrEmpty(kind))
        {
            return WorkflowActionResult.PermanentFailure("Until is required.");
        }

        var trigger = services.GetServices<IWorkflowWaitTrigger>()
            .FirstOrDefault(t => string.Equals(t.Kind, kind, StringComparison.Ordinal));
        if (trigger is null)
        {
            return WorkflowActionResult.PermanentFailure($"No wait trigger is registered for Until '{kind}'.");
        }

        if (context.Resumed is { } why)
        {
            return await FinishAsync(context, trigger, why, ct);
        }

        var target = await trigger.OpenAsync(context, ct);
        if (target.Problem is { } refused)
        {
            return WorkflowActionResult.PermanentFailure(refused);
        }

        var wait = new WorkflowWait
        {
            Kind = trigger.Kind,
            Key = target.Key,
            Expect = target.Expect,
            Description = target.Description,
            Baseline = target.Baseline,
            Deadline = DateTimeOffset.UtcNow + timeout,
        };

        if (await trigger.IsMetAsync(wait, ct))
        {
            return await KeptAsync(
                WorkflowActionResult.Success(Result(WorkflowResume.ConditionMet)) with { Note = "It had already happened when the step began." },
                trigger, wait, ct);
        }

        return WorkflowActionResult.Park(wait);
    }

    private async Task<WorkflowActionResult> FinishAsync(WorkflowContext context, IWorkflowWaitTrigger trigger, WorkflowResume why, CancellationToken ct)
    {
        if (why == WorkflowResume.ConditionMet)
        {
            var met = WorkflowActionResult.Success(Result(why));
            return context.Wait is { } resumed ? await KeptAsync(met, trigger, resumed, ct) : met;
        }

        // The deadline passed, but a signal can fail to arrive: the projection logs and drops one it
        // could not deliver. So the truth is read before the timeout is taken, and a wait that was met
        // is met, whatever woke the step.
        if (context.Wait is { } stored && await trigger.IsMetAsync(stored, ct))
        {
            return await KeptAsync(
                WorkflowActionResult.Success(Result(WorkflowResume.ConditionMet)) with { Note = "The wait ended at its deadline, and what it waited for had happened." },
                trigger, stored, ct);
        }

        var branch = context.Parameters.GetValueOrDefault(OnTimeoutParameter);
        if (string.IsNullOrWhiteSpace(branch))
        {
            var waited = context.Wait?.Description;
            return WorkflowActionResult.PermanentFailure(
                string.IsNullOrWhiteSpace(waited) ? "The wait timed out." : $"The wait timed out. It was waiting for {waited}.");
        }

        var conditional = new ConditionalAction(services, services.GetRequiredService<ILogger<ConditionalAction>>());
        var ran = await conditional.RunBranchAsync(
            context.Parameters, context.Content, ConditionalAction.TimeoutBranch, branch, context, ct);

        return ran.Succeeded ? WorkflowActionResult.Success(Result(why)) with { Note = ran.Note } : ran;
    }

    /// <summary>
    /// A link wait that was met keeps what it waited for and the newest answer it saw, a wait met when it began
    /// included, so a later link wait of the run for the same entry and transition asks for a newer answer.
    /// </summary>
    private static async Task<WorkflowActionResult> KeptAsync(
        WorkflowActionResult met, IWorkflowWaitTrigger trigger, WorkflowWait wait, CancellationToken ct) =>
        trigger is ActionLinkWaitTrigger link ? met with { Ended = await link.EndedAsync(wait, ct) } : met;

    private static Dictionary<string, string> Result(WorkflowResume why) => new() { [ResultOutput] = why.ToString() };
}
