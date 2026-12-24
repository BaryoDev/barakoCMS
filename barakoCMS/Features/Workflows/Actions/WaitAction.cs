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
/// for the field to change from what it held when the step began. It ships <c>ActionLink</c>:
/// <c>Transition</c> names a transition, and the step waits for a link for it to be confirmed after the
/// run began. And it ships <c>Poll</c>: <c>Request</c> names a stored GET request, sent every
/// <c>Interval</c> until the value at <c>Status</c> in the answer is in <c>Done</c> or <c>Failed</c>, with
/// <c>Job</c> for <c>{{poll.job}}</c> and <c>Pending</c> to make any other value a bad poll.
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
/// A trigger that names <c>PollEvery</c> in its target is polled: each time a poll comes due the runner calls
/// the step again, resumed with <see cref="WorkflowResume.Poll"/>, and the step asks the trigger how the thing
/// stands. A final state ends the step, anything else parks it again for another interval with the deadline
/// unchanged. At the deadline the trigger is asked once more before the timeout is taken. A configuration
/// test runs once, so there the first poll is made as the step opens.
/// </para>
/// <para>
/// A step with <c>OnTimeout</c> children that use credentials is saved and read the way a
/// Conditional's branches are. A Wait cannot be the undo of another step, and one inside a branch
/// cannot park: its caller reads that as a failure.
/// </para>
/// </remarks>
[WorkflowActionMetadata(
    Description = "Waits for an entry to reach a lifecycle state, for one of its fields to change or equal a value, for an action link for one of its transitions to be confirmed, or for an outside job a stored GET request is polled about, or for a deadline, then carries on or runs the OnTimeout steps",
    Group = WorkflowActionGroup.Flow,
    RequiredParameters = new[] { "Timeout", "Until" },
    OptionalParameters = new[] { "State", "Field", "Equals", "Transition", "Target", "ContentType", "Request", "Job", "Interval", "Status", "Done", "Failed", "Pending", "OnTimeout" },
    // Request is read as written, so entry data never chooses which request a poll sends. Job is read by the poll,
    // which judges it against the connector's grants before anything is resolved.
    SelfResolvedParameters = new[] { "Request", "Job", "OnTimeout" },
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
            return why == WorkflowResume.Poll
                ? await PollTickAsync(context, trigger, ct)
                : await FinishAsync(context, trigger, why, ct);
        }

        return await OpenAsync(context, trigger, timeout, ct);
    }

    /// <summary>The first call of the step: ask what to watch, end at once if it already happened, and otherwise park.</summary>
    private async Task<WorkflowActionResult> OpenAsync(WorkflowContext context, IWorkflowWaitTrigger trigger, TimeSpan timeout, CancellationToken ct)
    {
        // Retryable, as the runner's own refusal is: an earlier step can still be waiting on its retry.
        if (trigger is PollWaitTrigger && PollWaitTrigger.MissingOutput(context) is { } missing)
        {
            return WorkflowActionResult.Failure(missing);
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

        if (target.PollEvery is { } every)
        {
            if (WorkflowWaitLimits.PollProblem(every, timeout) is { } tooOften)
            {
                return WorkflowActionResult.PermanentFailure(tooOften);
            }

            wait.Poll = new WorkflowWaitPoll { EverySeconds = (int)every.TotalSeconds };
        }

        if (await trigger.IsMetAsync(wait, ct))
        {
            return await KeptAsync(
                WorkflowActionResult.Success(Result(WorkflowResume.ConditionMet)) with { Note = "It had already happened when the step began." },
                trigger, wait, ct);
        }

        // A configuration test runs once, so the first poll is made now and the case's canned answer decides it.
        return wait.Poll is not null && ConfigTestGate.InTest(services)
            ? AfterPoll(wait, await PollOnceAsync(context, trigger, wait, ct))
            : WorkflowActionResult.Park(wait);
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

        WorkflowWait? ended = null;
        if (context.Wait is { Poll: not null } polling && !PolledAtDeadline(polling))
        {
            var last = await PollOnceAsync(context, trigger, polling, ct);
            if (last.IsDone)
            {
                return Finished(last, polling, "The wait ended at its deadline, and what it waited for had happened.");
            }

            if (last.IsFailed)
            {
                return Failed(last, Stamped(polling, last, polling.Poll!.Failures));
            }

            // The poll at the deadline counts, so a wait that polled to the end shows every poll it made.
            ended = Stamped(polling, last, last.IsBad ? polling.Poll!.Failures + 1 : 0);
        }

        var branch = context.Parameters.GetValueOrDefault(OnTimeoutParameter);
        if (string.IsNullOrWhiteSpace(branch))
        {
            var waited = context.Wait?.Description;
            return WorkflowActionResult.PermanentFailure(
                string.IsNullOrWhiteSpace(waited) ? "The wait timed out." : $"The wait timed out. It was waiting for {waited}.")
                with { Ended = ended };
        }

        var conditional = new ConditionalAction(services, services.GetRequiredService<ILogger<ConditionalAction>>());
        var ran = await conditional.RunBranchAsync(
            context.Parameters, context.Content, ConditionalAction.TimeoutBranch, branch, context, ct);

        return ran.Succeeded ? WorkflowActionResult.Success(Result(why)) with { Note = ran.Note, Ended = ended } : ran with { Ended = ended };
    }

    /// <summary>
    /// The poll at the deadline is made once. A retry of an <c>OnTimeout</c> branch that failed finds it on the
    /// wait, made after the deadline claim, and goes to the branch again.
    /// </summary>
    private static bool PolledAtDeadline(WorkflowWait wait) => wait.Poll?.LastAt >= wait.ResumedAt;

    /// <summary>
    /// One poll that came due. A final state ends the step, and anything else parks it again with what this poll found.
    /// The deadline, the interval and the time of the next poll are not the step's to change: the runner keeps them.
    /// </summary>
    private async Task<WorkflowActionResult> PollTickAsync(WorkflowContext context, IWorkflowWaitTrigger trigger, CancellationToken ct)
    {
        if (context.Wait is not { Poll: { } poll } wait)
        {
            return WorkflowActionResult.PermanentFailure("The wait has no poll to make.");
        }

        var result = poll.Count >= WorkflowWaitLimits.MaxPollsPerWait
            ? WorkflowPollResult.Waiting()
            : await PollOnceAsync(context, trigger, wait, ct);

        return AfterPoll(wait, result);
    }

    /// <summary>What a poll of an open wait does to the step.</summary>
    private static WorkflowActionResult AfterPoll(WorkflowWait wait, WorkflowPollResult result)
    {
        var poll = wait.Poll!;
        if (result.IsDone)
        {
            return Finished(result, wait, null);
        }

        if (result.IsFailed)
        {
            return Failed(result, Stamped(wait, result, poll.Failures));
        }

        var failures = result.IsBad ? poll.Failures + 1 : 0;
        if (result.IsBad && (Refused(result) || failures >= WorkflowWaitLimits.MaxBadPollsInARow))
        {
            return WorkflowActionResult.PermanentFailure(GaveUpOn(result, failures))
                with { ResponseStatus = result.HttpStatus, Ended = Stamped(wait, result, failures) };
        }

        var again = new WorkflowWait
        {
            Kind = wait.Kind,
            Key = wait.Key,
            Expect = wait.Expect,
            Description = wait.Description,
            Baseline = wait.Baseline,
            Deadline = wait.Deadline,
            Poll = new WorkflowWaitPoll
            {
                EverySeconds = poll.EverySeconds,
                Failures = failures,
                LastOutcome = result.IsBad ? result.Outcome : WorkflowPollOutcome.Waiting,
                LastHttpStatus = result.HttpStatus,
            },
        };

        return WorkflowActionResult.Park(again) with
        {
            ResponseStatus = result.HttpStatus,
            Note = result.IsBad ? BadPollNote(result) : null,
        };
    }

    /// <summary>
    /// Asks the trigger once, within <see cref="WorkflowWaitLimits.PollTimeLimit"/>. A poll that throws or runs long is a bad
    /// one, and says nothing of what the exception held. A module's trigger is not asked in a configuration test, which must
    /// not reach a real service.
    /// </summary>
    private async Task<WorkflowPollResult> PollOnceAsync(WorkflowContext context, IWorkflowWaitTrigger trigger, WorkflowWait wait, CancellationToken ct)
    {
        if (trigger.Kind.Contains('.', StringComparison.Ordinal) && ConfigTestGate.InTest(services))
        {
            return WorkflowPollResult.Waiting();
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(WorkflowWaitLimits.PollTimeLimit);

        try
        {
            // A copy, so what the trigger does to the wait it is handed changes nothing the runner stores.
            return await trigger.PollAsync(context, Copy(wait), limit.Token).WaitAsync(WorkflowWaitLimits.PollTimeLimit, ct)
                ?? WorkflowPollResult.Bad(WorkflowPollOutcome.Unknown);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return WorkflowPollResult.Bad(WorkflowPollOutcome.TimedOut);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            services.GetService<ILogger<WaitAction>>()?.LogWarning(
                "A poll of a {Kind} wait of run {RunId} threw {ExceptionType}",
                barakoCMS.Infrastructure.Logging.LogSafe.Value(wait.Kind),
                barakoCMS.Infrastructure.Logging.LogSafe.Value(context.Parameters.GetValueOrDefault("RunId") ?? string.Empty),
                ex.GetType().Name);
            return WorkflowPollResult.Bad(WorkflowPollOutcome.Unknown);
        }
    }

    private static WorkflowWait Copy(WorkflowWait wait) => new()
    {
        Kind = wait.Kind,
        Key = wait.Key,
        Expect = wait.Expect,
        Description = wait.Description,
        Deadline = wait.Deadline,
        ParkedAt = wait.ParkedAt,
        ResumedBy = wait.ResumedBy,
        ResumedAt = wait.ResumedAt,
        Baseline = wait.Baseline,
        Poll = wait.Poll is { } poll
            ? new WorkflowWaitPoll
            {
                NextAt = poll.NextAt, Count = poll.Count, LastAt = poll.LastAt, LastOutcome = poll.LastOutcome,
                LastHttpStatus = poll.LastHttpStatus, Failures = poll.Failures, EverySeconds = poll.EverySeconds,
            }
            : null,
    };

    /// <summary>The step ends met, with what the poll found, and the wait is kept ended with the poll that ended it.</summary>
    private static WorkflowActionResult Finished(WorkflowPollResult done, WorkflowWait wait, string? note)
    {
        var now = DateTimeOffset.UtcNow;
        var outputs = new Dictionary<string, string>(done.Outputs, StringComparer.Ordinal)
        {
            [ResultOutput] = WorkflowResume.ConditionMet.ToString(),
        };

        return WorkflowActionResult.Success(outputs) with
        {
            Note = note,
            ResponseStatus = done.HttpStatus,
            Ended = new WorkflowWait
            {
                Kind = wait.Kind,
                Key = wait.Key,
                Expect = wait.Expect,
                Description = wait.Description,
                Deadline = wait.Deadline,
                ParkedAt = wait.ParkedAt,
                ResumedBy = WorkflowResume.ConditionMet,
                ResumedAt = now,
                Poll = new WorkflowWaitPoll
                {
                    EverySeconds = wait.Poll?.EverySeconds ?? 0,
                    Count = (wait.Poll?.Count ?? 0) + 1,
                    LastAt = now,
                    LastOutcome = WorkflowPollOutcome.Waiting,
                    LastHttpStatus = done.HttpStatus,
                },
            },
        };
    }

    private static WorkflowActionResult Failed(WorkflowPollResult failed, WorkflowWait ended) =>
        WorkflowActionResult.PermanentFailure(string.IsNullOrWhiteSpace(failed.Reason) ? "What the step waited for failed." : failed.Reason)
            with { ResponseStatus = failed.HttpStatus, Ended = ended };

    /// <summary>
    /// The wait as it stands once a poll that ended the step has been counted: the poll, how it went and no next one, so the
    /// run does not show an open wait with a poll due in the past. Keeps the reason that claimed the step.
    /// </summary>
    private static WorkflowWait Stamped(WorkflowWait wait, WorkflowPollResult last, int failures)
    {
        var stamped = Copy(wait);
        stamped.Poll = new WorkflowWaitPoll
        {
            EverySeconds = wait.Poll?.EverySeconds ?? 0,
            Count = (wait.Poll?.Count ?? 0) + 1,
            LastAt = DateTimeOffset.UtcNow,
            LastOutcome = last.IsBad ? last.Outcome : last.IsFailed ? WorkflowPollOutcome.Failed : WorkflowPollOutcome.Waiting,
            LastHttpStatus = last.HttpStatus,
            Failures = failures,
        };

        return stamped;
    }

    /// <summary>A refused credential does not mend itself between two polls, so one refusal is enough.</summary>
    private static bool Refused(WorkflowPollResult bad) =>
        bad.Outcome == WorkflowPollOutcome.Refused || bad.HttpStatus is 401 or 403;

    /// <summary>Fixed words and numbers only: what a service answered is never in the text.</summary>
    private static string GaveUpOn(WorkflowPollResult bad, int failures)
    {
        var answer = bad.HttpStatus is { } status ? $" The last answer was HTTP {status}." : string.Empty;
        return Refused(bad)
            ? $"The poll was refused, so the step stopped waiting.{answer}"
            : $"The poll failed {failures} times in a row.{answer}";
    }

    private static string BadPollNote(WorkflowPollResult bad) =>
        $"A poll did not get a good answer ({bad.Outcome}).{(bad.HttpStatus is { } status ? $" The last answer was HTTP {status}." : string.Empty)}";

    /// <summary>
    /// A link wait that was met keeps what it waited for and the newest answer it saw, a wait met when it began
    /// included, so a later link wait of the run for the same entry and transition asks for a newer answer.
    /// </summary>
    private static async Task<WorkflowActionResult> KeptAsync(
        WorkflowActionResult met, IWorkflowWaitTrigger trigger, WorkflowWait wait, CancellationToken ct) =>
        trigger is ActionLinkWaitTrigger link ? met with { Ended = await link.EndedAsync(wait, ct) } : met;

    private static Dictionary<string, string> Result(WorkflowResume why) => new() { [ResultOutput] = why.ToString() };
}
