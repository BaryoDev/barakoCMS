using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using Marten.Linq.MatchesSql;

namespace barakoCMS.Features.Workflows.Decisions.List;

internal sealed class Request : PaginatedRequest
{
}

internal sealed class OptionResponse
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

/// <summary>An open decision the caller may answer. No run internals.</summary>
internal sealed class DecisionResponse
{
    public Guid TaskId { get; set; }

    /// <summary>The task's title. Plain text: core never renders it as HTML.</summary>
    public string Title { get; set; } = string.Empty;

    public List<OptionResponse> Options { get; set; } = [];

    public DateTimeOffset Deadline { get; set; }

    public string Workflow { get; set; } = string.Empty;
}

/// <summary>
/// GET /api/workflow-decisions: the open decisions the caller may answer, soonest deadline first.
/// </summary>
/// <remarks>
/// <para>
/// A role assignee may hold no read right on the task type, so this is how they find a decision. It is
/// built from the runs waiting on a decision and confirmed against each task, so a decision whose task
/// was deleted is left out. Who may answer is read from the run's wait, as the answer route reads it, and
/// only a decision whose deadline has not passed and whose workflow is switched on is listed. The title is the one
/// stored on the wait.
/// </para>
/// <para>
/// The runs are found by a text match on the stored wait kind: the run has an indexed key for a wait but none
/// for its kind, and a new index would need a migration. A tenant has at most <c>Workflows:MaxWaitingRuns</c>
/// runs waiting, so the read is bounded by that and by the batch it is made in.
/// </para>
/// </remarks>
internal sealed class Endpoint(
    IDocumentSession session,
    TenancyOptions tenancy,
    IConfiguration configuration) : Endpoint<Request, PaginatedResponse<DecisionResponse>>
{
    private const int Batch = 100;

    public override void Configure()
    {
        Get("/api/workflow-decisions");
        Claims("UserId");
        Description(b => b
            .Produces<PaginatedResponse<DecisionResponse>>(200)
            .Produces(403)
            .WithTags("Workflows"));
        Summary(s =>
        {
            s.Summary = "List the workflow decisions the caller may answer.";
            s.Description = "The open decisions assigned to the caller or to a role the caller holds, soonest deadline first.";
        });
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var user = await DecisionAssignee.CallerAsync(session, User, tenancy, ct);
        if (user is null)
        {
            ThrowError("Only a signed-in user has decisions to answer.", 403);
            return;
        }

        var roles = await DecisionAssignee.HeldRoleIdsAsync(session, user, ct);
        var mine = await OpenFor(user, roles, ct);

        // The title is the one stored on the wait, never the task entry, which anyone with update on its type can edit.
        // The entry is only checked to still exist, since the answer route needs it, and the workflow to be switched on.
        var ids = mine.Select(m => Guid.Parse(m.Wait.Key)).ToArray();
        var tasks = ids.Length == 0
            ? []
            : (await session.Query<barakoCMS.Models.Content>().Where(c => ids.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct)).ToHashSet();

        var workflowIds = mine.Select(m => m.Run.WorkflowDefinitionId).Distinct().ToArray();
        var enabled = workflowIds.Length == 0
            ? []
            : (await session.LoadManyAsync<WorkflowDefinition>(ct, workflowIds)).Where(d => d.Enabled).Select(d => d.Id).ToHashSet();

        var items = mine
            .Where(m => tasks.Contains(Guid.Parse(m.Wait.Key)) && enabled.Contains(m.Run.WorkflowDefinitionId))
            .OrderBy(m => m.Wait.Deadline)
            .Select(m => new DecisionResponse
            {
                TaskId = Guid.Parse(m.Wait.Key),
                Title = DecisionOptions.Clean(m.Wait.Title),
                Options = [.. m.Options.Select(o => new OptionResponse { Id = o.Id, Label = o.Label })],
                Deadline = m.Wait.Deadline,
                Workflow = m.Run.WorkflowName,
            })
            .ToList();

        await Send.ResponseAsync(items.ToPagedResponse(req), cancellation: ct);
    }

    private sealed record Open(WorkflowRun Run, WorkflowWait Wait, List<DecisionOption> Options);

    /// <summary>The decisions waiting on an answer that this user may give, read a batch of runs at a time.</summary>
    private async Task<List<Open>> OpenFor(barakoCMS.Models.User user, IReadOnlySet<Guid> roles, CancellationToken ct)
    {
        var found = new List<Open>();
        var limit = WorkflowWaitLimits.MaxWaitingRuns(configuration) + Batch;
        var scanned = 0;
        Guid? after = null;

        while (scanned < limit)
        {
            var query = session.Query<WorkflowRun>()
                .Where(r => r.Status == RunStatus.Parked && r.MatchesSql("d.data::text like ?", "%" + DecisionTasks.Kind + "%"));
            if (after is { } last) query = query.Where(r => r.Id.CompareTo(last) > 0);

            var page = await query.OrderBy(r => r.Id).Take(Batch).ToListAsync(ct);

            foreach (var run in page)
            {
                foreach (var attempt in run.Actions.Where(a => a.ActionType == DecisionTasks.Kind))
                {
                    if (DecisionStanding.Of(run, attempt, null, user.Id) != Standing.Open
                        || !DecisionTasks.TryTaskId(attempt.Wait?.Key, out _)
                        || !DecisionAssignee.Matches(attempt.Wait!.Assignee, user, roles)
                        || !DecisionOptions.TryParse(attempt.Parameters.GetValueOrDefault(DecisionOptions.Parameter), out var options, out _))
                    {
                        continue;
                    }

                    found.Add(new Open(run, attempt.Wait, options));
                }
            }

            scanned += page.Count;
            if (page.Count < Batch) break;
            after = page[^1].Id;
        }

        return found;
    }
}
