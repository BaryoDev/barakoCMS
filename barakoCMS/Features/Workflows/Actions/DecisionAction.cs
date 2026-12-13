using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows.Decisions;
using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Workflow action that asks a person: it makes a task for a named user or role with a list of
/// options, parks the run, and carries on with the steps of the option that person picks.
/// </summary>
/// <remarks>
/// <para>
/// The task is an ordinary entry of <c>TaskType</c> (default <c>Task</c>), made as CreateTask makes
/// one and found again by the attempt's key, so a crash between making it and parking finds it again.
/// The wait is of kind <c>Decision</c> and keyed by the task id. It carries the assignee, resolved when
/// the step began, and the answer route reads who may answer and which options exist from the run, never
/// from the entry.
/// </para>
/// <para>
/// <c>POST /api/workflow-decisions/{taskId}/answer</c> resumes the run through the claim the deadline
/// shares, putting the option on the wait. The step is then called again and runs <c>Branch.</c> and the
/// option's id, a list of child actions as a Conditional's branch is. Resumed by the deadline it runs
/// <c>OnTimeout</c>, or without one fails for good. Outputs are <c>option</c> (empty on a timeout) and
/// <c>result</c> (<c>ConditionMet</c> or <c>TimedOut</c>). A retry of a failed step opens the same task
/// again with a new deadline.
/// </para>
/// <para>
/// Like a Wait it cannot be the undo of another step or sit inside a branch, and with no
/// <c>onFailure</c> set it halts the run when it fails.
/// </para>
/// </remarks>
[WorkflowActionMetadata(
    Description = "Asks a named user or role to pick one of a list of options, then carries on with the steps of the option picked, or the OnTimeout steps. One Branch.<id> parameter per option holds its steps",
    Group = WorkflowActionGroup.Flow,
    RequiredParameters = new[] { "Title", "Options", "Timeout" },
    OptionalParameters = new[] { "AssigneeUser", "AssigneeRole", "TaskType", "OnTimeout" },
    SelfResolvedParameters = new[] { "Options", "OnTimeout", "AssigneeUser", "AssigneeRole" },
    ExampleJson = @"{""Type"":""Decision"",""Parameters"":{""AssigneeRole"":""Finance"",""Title"":""Approve the refund for {{data.Name}}"",""Options"":""[{\""id\"":\""approve\"",\""label\"":\""Approve\""},{\""id\"":\""reject\"",\""label\"":\""Reject\""}]"",""Timeout"":""48h"",""Branch.approve"":""[{\""Type\"":\""Email\"",\""Parameters\"":{\""To\"":\""customer@example.com\"",\""Subject\"":\""Approved\"",\""Body\"":\""Your refund is approved.\""}}]""}}")]
internal sealed class DecisionAction(
    IDocumentSession session, IContentWriter contentWriter, IServiceProvider services,
    ILogger<DecisionAction> logger, Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : IWorkflowAction
{
    public const string AssigneeUserParameter = "AssigneeUser";
    public const string AssigneeRoleParameter = "AssigneeRole";
    public const string TaskTypeParameter = "TaskType";
    public const string TitleParameter = "Title";

    public const string OptionOutput = "option";
    public const string ResultOutput = "result";

    public string Type => DecisionTasks.Kind;

    public bool HonoursIdempotencyKey => true;

    public bool SafeInConfigTest => true;

    /// <inheritdoc />
    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct) =>
        Task.FromResult(WorkflowActionResult.PermanentFailure("A Decision step runs only as a step of a run."));

    /// <inheritdoc />
    public async Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct)
    {
        var parameters = context.Parameters;

        if (!WorkflowWaitLimits.TryParseTimeout(parameters.GetValueOrDefault(WaitAction.TimeoutParameter), out var timeout, out var problem))
        {
            return WorkflowActionResult.PermanentFailure(problem!);
        }

        if (!DecisionOptions.TryParse(parameters.GetValueOrDefault(DecisionOptions.Parameter), out var options, out problem))
        {
            return WorkflowActionResult.PermanentFailure(problem!);
        }

        return context.Resumed is { } why
            ? await FinishAsync(context, options, why, ct)
            : await OpenAsync(context, options, timeout, ct);
    }

    private async Task<WorkflowActionResult> OpenAsync(
        WorkflowContext context, List<DecisionOption> options, TimeSpan timeout, CancellationToken ct)
    {
        var parameters = context.Parameters;

        var title = DecisionOptions.Clean(parameters.GetValueOrDefault(TitleParameter));
        if (title.Length == 0) return WorkflowActionResult.PermanentFailure("Title is required.");
        if (title.Length > DecisionOptions.MaxTitleLength)
            return WorkflowActionResult.PermanentFailure($"Title is at most {DecisionOptions.MaxTitleLength} characters once its placeholders are filled.");

        var (assignee, display, refusal) = await ResolveAssigneeAsync(parameters, ct);
        if (assignee is null) return WorkflowActionResult.PermanentFailure(refusal!);

        var taskType = parameters.TryGetValue(TaskTypeParameter, out var named) && !string.IsNullOrWhiteSpace(named) ? named.Trim() : "Task";
        var taskId = TaskEntries.IdFor(parameters);
        var runId = Guid.TryParse(parameters.GetValueOrDefault("RunId"), out var parsedRun) ? parsedRun : (Guid?)null;
        var deadline = DateTimeOffset.UtcNow + timeout;

        // Before the task is made, so a tenant at its bound is not left with an open task that has no wait.
        var limit = WorkflowWaitLimits.MaxWaitingRuns(configuration);
        if (await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked, ct) >= limit)
        {
            return WorkflowActionResult.Failure(WorkflowWaitLimits.AtTheBound(limit));
        }

        var (earlier, existing) = await TaskEntries.FindAsync(session, taskId, taskType, runId, parameters, ct);
        if (earlier == TaskEntries.Found.Foreign) return TaskEntries.NotOurs();

        if (existing is not null)
        {
            // A rerun after a crash, or a retry of a failed step: the same task, open again, with the new deadline.
            await DecisionTasks.MarkAsync(contentWriter, session, logger, existing, DecisionTasks.Open, existing.LastModifiedBy, null, deadline, ct);
        }
        else if (await CreateTaskAsync(context, taskType, taskId, runId, title, options, display, deadline, ct) is { } failed)
        {
            return failed;
        }

        return WorkflowActionResult.Park(new WorkflowWait
        {
            Kind = DecisionTasks.Kind,
            Key = DecisionTasks.KeyOf(taskId),
            Description = DecisionAssignee.IsRole(assignee)
                ? $"a decision from the role '{display}'"
                : "a decision from a named user",
            Deadline = deadline,
            Assignee = assignee,
            Nonce = Guid.NewGuid().ToString("N"),
            Title = title,
        });
    }

    /// <summary>
    /// The stored form of who may answer and what to show of it, or the reason there is nobody: exactly one of
    /// the two parameters, as written, naming someone who exists here.
    /// </summary>
    private async Task<(string? Assignee, string Display, string? Refusal)> ResolveAssigneeAsync(Dictionary<string, string> parameters, CancellationToken ct)
    {
        var userText = parameters.GetValueOrDefault(AssigneeUserParameter)?.Trim();
        var roleText = parameters.GetValueOrDefault(AssigneeRoleParameter)?.Trim();

        if (string.IsNullOrEmpty(userText) == string.IsNullOrEmpty(roleText))
        {
            return (null, string.Empty, $"Name exactly one of {AssigneeUserParameter} and {AssigneeRoleParameter}.");
        }

        if ((string.IsNullOrEmpty(userText) ? roleText : userText)!.Contains("{{", StringComparison.Ordinal))
        {
            return (null, string.Empty, "The assignee is written out, never a placeholder, so whoever wrote the entry cannot name who decides.");
        }

        if (!string.IsNullOrEmpty(roleText))
        {
            if (roleText.Length > DecisionOptions.MaxRoleLength) return (null, string.Empty, $"{AssigneeRoleParameter} is at most {DecisionOptions.MaxRoleLength} characters.");

            var roles = await DecisionAssignee.ReachableRolesAsync(session, roleText, ct);
            return roles.Count switch
            {
                0 => (null, string.Empty, $"The role '{roleText}' does not exist in this tenant."),
                > 1 => (null, string.Empty, $"The role name '{roleText}' matches more than one role this tenant reaches, so it does not say who may answer."),
                _ => (DecisionAssignee.ForRole(roles[0].Id), roles[0].Name, null),
            };
        }

        if (!Guid.TryParse(userText, out var userId))
        {
            return (null, string.Empty, $"{AssigneeUserParameter} must be a user id.");
        }

        var user = await session.LoadAsync<User>(userId, ct);
        if (user is null) return (null, string.Empty, "The user named in AssigneeUser does not exist.");
        if (AccountBlock.Is(user)) return (null, string.Empty, "The user named in AssigneeUser is blocked.");

        return await ScheduledRunIdentity.TenantDenialAsync(session, user, services.GetService<TenancyOptions>(), ct) is not null
            ? (null, string.Empty, "The user named in AssigneeUser has no access to this tenant.")
            : (DecisionAssignee.ForUser(user.Id), user.Id.ToString(), null);
    }

    /// <summary>Makes the task entry. Null when it was made, else the failure.</summary>
    private async Task<WorkflowActionResult?> CreateTaskAsync(
        WorkflowContext context, string taskType, Guid taskId, Guid? runId, string title, List<DecisionOption> options,
        string display, DateTimeOffset deadline, CancellationToken ct)
    {
        // The task type's lock comes before its definition is read, and holds until the entry is saved.
        await barakoCMS.Infrastructure.Jobs.FieldChanges.LockTypeSharedAsync(session, taskType, ct);

        var (_, typeRefusal) = await TaskEntries.ReadTypeAsync(session, configuration, taskType, [], ct);
        if (typeRefusal is not null) return WorkflowActionResult.PermanentFailure(typeRefusal);

        var data = new Dictionary<string, object>
        {
            ["Title"] = title,
            ["SourceContentId"] = context.Content.Id.ToString(),
            ["SourceContentType"] = context.Content.ContentType,
        };
        DecisionTasks.Describe(data, options, display, deadline);

        if (context.RunAs is { } user
            && await ScheduledRunIdentity.CreateRefusalAsync(services, taskType, data, DecisionTasks.ServerKeys, user, ct) is { } denied)
        {
            return WorkflowActionResult.PermanentFailure(denied);
        }

        var created = new barakoCMS.Events.ContentCreated(
            taskId, taskType, data, barakoCMS.Models.ContentStatus.Draft, context.RunAs ?? context.Content.LastModifiedBy,
            null, barakoCMS.Models.SensitivityLevel.Public, DateTime.UtcNow);

        var written = await TaskEntries.WriteAsync(contentWriter, session, logger, created, taskType, context.Content.Id, runId, ct);
        return written.Succeeded ? null : written;
    }

    private async Task<WorkflowActionResult> FinishAsync(WorkflowContext context, List<DecisionOption> options, WorkflowResume why, CancellationToken ct)
    {
        var task = DecisionTasks.TryTaskId(context.Wait?.Key, out var taskId) ? await session.LoadAsync<barakoCMS.Models.Content>(taskId, ct) : null;

        if (why == WorkflowResume.ConditionMet)
        {
            var option = context.Wait?.Received?.GetValueOrDefault(DecisionTasks.OptionKey);
            if (option is null || !options.Any(o => string.Equals(o.Id, option, StringComparison.Ordinal)))
            {
                return WorkflowActionResult.PermanentFailure("The answer does not name one of the options.");
            }

            if (task is not null)
            {
                var by = Guid.TryParse(context.Wait?.Received?.GetValueOrDefault(DecisionTasks.ByKey), out var answeredBy) ? answeredBy : task.LastModifiedBy;
                await DecisionTasks.MarkAsync(contentWriter, session, logger, task, DecisionTasks.Answered, by, option, null, ct);
            }

            return await RunBranchAsync(
                context, new ConditionalAction.Branch(option, BranchParameters.OptionPrefix + option),
                context.Parameters.GetValueOrDefault(BranchParameters.OptionPrefix + option), option, why, ct);
        }

        if (task is not null)
        {
            await DecisionTasks.MarkAsync(contentWriter, session, logger, task, DecisionTasks.TimedOut, task.LastModifiedBy, null, null, ct);
        }

        var onTimeout = context.Parameters.GetValueOrDefault(WaitAction.OnTimeoutParameter);
        return string.IsNullOrWhiteSpace(onTimeout)
            ? WorkflowActionResult.PermanentFailure("The decision timed out.")
            : await RunBranchAsync(context, ConditionalAction.TimeoutBranch, onTimeout, string.Empty, why, ct);
    }

    private async Task<WorkflowActionResult> RunBranchAsync(
        WorkflowContext context, ConditionalAction.Branch branch, string? steps, string option, WorkflowResume why, CancellationToken ct)
    {
        var outputs = new Dictionary<string, string> { [OptionOutput] = option, [ResultOutput] = why.ToString() };
        if (string.IsNullOrWhiteSpace(steps)) return WorkflowActionResult.Success(outputs);

        var conditional = new ConditionalAction(services, services.GetRequiredService<ILogger<ConditionalAction>>());
        var ran = await conditional.RunBranchAsync(context.Parameters, context.Content, branch, steps, context, ct);

        return ran.Succeeded ? WorkflowActionResult.Success(outputs) with { Note = ran.Note } : ran;
    }
}
