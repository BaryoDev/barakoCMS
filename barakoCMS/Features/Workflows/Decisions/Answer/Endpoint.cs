using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Workflows.Decisions.Answer;

/// <summary>
/// POST /api/workflow-decisions/{taskId}/answer: the person a decision is assigned to picks an option,
/// and the run carries on with the steps of that option.
/// </summary>
/// <remarks>
/// <para>
/// Who may answer, which options exist and whether the run still waits on this task are read from the
/// run's attempt and its wait, never from the task entry, which anyone with update on its type can edit.
/// The caller has to be a signed-in user (not an API key, a station or a service principal) who is the
/// named user or holds the named role in this tenant now, so removing the role closes the door at once.
/// </para>
/// <para>
/// Nothing is said about where a decision stands, apart from a decision still being opened, until the
/// caller is the assignee. A task id with no decision behind it answers 404 either way.
/// </para>
/// <para>
/// The answer is the claim the deadline shares: one write of the run, which <c>run.Resume</c> refuses
/// once the wait has ended, so a second answer, an answer after the deadline and an answer to a run that
/// was stopped change nothing and answer 409. A repeat of the same answer by the same user, which a lost
/// response causes, answers 200 and changes nothing. A task id of another tenant, or of an entry that is
/// no decision, answers 404. The claim also names the park the caller was checked against, so an answer
/// cannot resume the step after a retry parked it again. A run whose workflow is switched off or gone, or
/// whose entry was deleted, answers 409 and changes nothing.
/// </para>
/// <para>
/// The task entry and the audit row are written after the claim and are best effort: the run is the
/// truth, and the resumed step marks the entry again.
/// </para>
/// </remarks>
internal sealed class Endpoint(
    IDocumentSession session,
    IDocumentStore store,
    WorkflowWaits waits,
    IContentWriter contentWriter,
    TenancyOptions tenancy,
    TenantContext tenant,
    ILogger<Endpoint> logger) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/workflow-decisions/{taskId}/answer");
        Claims("UserId");
        Description(b => b
            .Produces<Response>(200)
            .Produces(400)
            .Produces(403)
            .Produces(404)
            .Produces(409)
            .WithTags("Workflows"));
        Summary(s =>
        {
            s.Summary = "Answer a workflow decision.";
            s.Description = "Picks one of the options of a Decision step. Only the user or a holder of the role the decision is assigned to may answer, once, before its deadline.";
        });
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var user = await DecisionAssignee.CallerAsync(session, User, tenancy, ct);
        if (user is null)
        {
            ThrowError("Only the user a decision is assigned to, or a holder of the role it is assigned to, may answer it.", 403);
            return;
        }

        var task = await session.LoadAsync<barakoCMS.Models.Content>(req.TaskId, ct);
        if (task?.SourceRunId is not { } runId)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var run = await session.LoadAsync<WorkflowRun>(runId, ct);
        var attempt = run is null ? null : DecisionOf(run, req.TaskId);
        if (run is null || attempt is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        // Nothing is said about the state of a decision until the caller is the one it is for.
        if (attempt.Wait is null)
        {
            if (DecisionStanding.Of(run, attempt, null, user.Id) == Standing.NotReady) RefuseNotReady();
            await Send.NotFoundAsync(ct);
            return;
        }

        await RequireAssigneeAsync(attempt.Wait, user, ct);

        var options = DecisionOptions.TryParse(attempt.Parameters.GetValueOrDefault(DecisionOptions.Parameter), out var listed, out _) ? listed : [];
        if (!options.Any(o => string.Equals(o.Id, req.Option, StringComparison.Ordinal)))
        {
            ThrowError($"Option must be one of: {string.Join(", ", options.Select(o => o.Id))}.", 400);
            return;
        }

        await AnswerAsync(req, user, task, run, attempt, ct);
    }

    private static WorkflowActionAttempt? DecisionOf(WorkflowRun run, Guid taskId) =>
        run.Actions.FirstOrDefault(a =>
            a.ActionType == DecisionTasks.Kind && DeterministicId.From(a.IdempotencyKey) == taskId);

    private async Task RequireAssigneeAsync(WorkflowWait wait, barakoCMS.Models.User user, CancellationToken ct)
    {
        var roles = DecisionAssignee.IsRole(wait.Assignee)
            ? await DecisionAssignee.HeldRoleIdsAsync(session, user, ct)
            : [];

        if (!DecisionAssignee.Matches(wait.Assignee, user, roles))
        {
            ThrowError("Only the user a decision is assigned to, or a holder of the role it is assigned to, may answer it.", 403);
        }
    }

    private async Task AnswerAsync(
        Request req, barakoCMS.Models.User user, barakoCMS.Models.Content task, WorkflowRun run, WorkflowActionAttempt attempt, CancellationToken ct)
    {
        var standing = DecisionStanding.Of(run, attempt, req.Option, user.Id);
        if (standing == Standing.Repeat)
        {
            await Send.OkAsync(new Response { TaskId = req.TaskId, Option = req.Option }, ct);
            return;
        }

        if (standing != Standing.Open)
        {
            if (standing == Standing.Stopped) await MarkCancelledAsync(task, ct);
            ThrowError(Reason(standing, attempt.Wait), 409);
            return;
        }

        if (await RefusalToTakeAsync(run, ct) is { } refusal) ThrowError(refusal, 409);

        // The park this caller was authorised against: an answer cannot resume the same step parked again.
        var (key, nonce, assignee) = (DecisionTasks.KeyOf(req.TaskId), attempt.Wait!.Nonce, attempt.Wait.Assignee);
        var claimed = await waits.ResumeAsync(
            run.Id, WorkflowResume.ConditionMet,
            w => w.Kind == DecisionTasks.Kind && w.Key == key && w.ResumedBy is null && w.Deadline > DateTimeOffset.UtcNow
                 && w.Nonce == nonce && w.Assignee == assignee,
            ct,
            w => w.Received = new Dictionary<string, string>
            {
                [DecisionTasks.OptionKey] = req.Option,
                [DecisionTasks.ByKey] = user.Id.ToString(),
            });

        if (!claimed)
        {
            await RefuseLostClaimAsync(req, user, run.Id, key, ct);
            return;
        }

        await RecordAsync(req, user, task, run, ct);
        await Send.OkAsync(new Response { TaskId = req.TaskId, Option = req.Option }, ct);
    }

    /// <summary>
    /// Why the run could not carry the answer out, or null. A workflow switched off or deleted since the run
    /// parked never runs the branch, and a run whose entry was deleted skips the step, as any step is skipped, so
    /// both are refused here and the answerer is told, and nothing changes.
    /// </summary>
    private async Task<string?> RefusalToTakeAsync(WorkflowRun run, CancellationToken ct)
    {
        var definition = await session.LoadAsync<WorkflowDefinition>(run.WorkflowDefinitionId, ct);
        if (definition is not { Enabled: true })
        {
            return "The workflow of that decision is switched off or deleted, so it takes no answer.";
        }

        var hasEntry = run.TriggerEvent is not (WorkflowEvents.Schedule or WorkflowEvents.Deleted);
        if (hasEntry && await session.LoadAsync<barakoCMS.Models.Content>(run.ContentId, ct) is null)
        {
            return "The entry that decision is about no longer exists, so the run cannot carry the answer out.";
        }

        return null;
    }

    /// <summary>The claim went to somebody else, or the deadline passed first: say which, from the run as it is stored now.</summary>
    private async Task RefuseLostClaimAsync(Request req, barakoCMS.Models.User user, Guid runId, string key, CancellationToken ct)
    {
        await using var read = store.QuerySession(session.TenantId);
        var run = await read.LoadAsync<WorkflowRun>(runId, ct);
        var attempt = run?.Actions.FirstOrDefault(a => a.Wait is { } w && w.Kind == DecisionTasks.Kind && w.Key == key);

        var standing = run is null || attempt is null ? Standing.Closed : DecisionStanding.Of(run, attempt, req.Option, user.Id);
        if (standing == Standing.Repeat)
        {
            await Send.OkAsync(new Response { TaskId = req.TaskId, Option = req.Option }, ct);
            return;
        }

        ThrowError(standing == Standing.Open ? "The run was changing while the answer was being saved. Send it again." : Reason(standing, attempt?.Wait), 409);
    }

    private async Task RecordAsync(Request req, barakoCMS.Models.User user, barakoCMS.Models.Content task, WorkflowRun run, CancellationToken ct)
    {
        try
        {
            await AuditLog.RecordAsync(session, tenant.Slug, "workflow.decision.answered", user.Id, user.Username,
                targetType: nameof(barakoCMS.Models.Content), targetId: req.TaskId.ToString(),
                metadata: new Dictionary<string, object> { ["workflow"] = run.WorkflowName, ["option"] = req.Option }, ct: ct);
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The answer to decision {TaskId} was taken but its audit row could not be written.", req.TaskId);
        }

        await DecisionTasks.MarkAsync(contentWriter, session, logger, task, DecisionTasks.Answered, user.Id, req.Option, null, ct);
    }

    private async Task MarkCancelledAsync(barakoCMS.Models.Content task, CancellationToken ct)
    {
        if (DecisionTasks.StateOf(task) == DecisionTasks.Open)
        {
            await DecisionTasks.MarkAsync(contentWriter, session, logger, task, DecisionTasks.Cancelled, task.LastModifiedBy, null, null, ct);
        }
    }

    private void RefuseNotReady()
    {
        HttpContext.Response.Headers.RetryAfter = "1";
        ThrowError("That decision is not ready for an answer yet. Try again in a moment.", 409);
    }

    private static string Reason(Standing standing, WorkflowWait? wait) => standing switch
    {
        Standing.Stopped => "That decision was stopped with its run, so it takes no answer.",
        Standing.TimedOut => "The time to answer that decision has passed.",
        Standing.Answered => $"That decision was already answered with '{wait?.Received?.GetValueOrDefault(DecisionTasks.OptionKey)}'.",
        _ => "That decision is no longer open.",
    };
}
