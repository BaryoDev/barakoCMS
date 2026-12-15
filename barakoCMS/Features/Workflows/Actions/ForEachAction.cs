using System.Globalization;
using System.Text.Json;
using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Stages one run of another workflow for each entry a saved query finds, so each entry is run and
/// retried on its own and no definition has to loop.
/// </summary>
/// <remarks>
/// <c>{ "Type": "ForEach", "Parameters": { "Query": "open-time-entries", "Workflow": "close-time-entry", "Cap": "500" },
/// "Capture": ["staged", "existing"] }</c>. The query is a saved one, read as the user behind the
/// event exactly as a Query step reads it, or as the user a run on a clock acts as. The workflow is named by its name, in the run's tenant,
/// and is started for each entry as a manual start is: no event of its own, the same conditions.
///
/// Safe to run again. Each staged run's id is made from this run, the target workflow and the entry,
/// so a retry of the step, a takeover after a node stopped, or a replay stages nothing for an entry
/// that already has its run, and the output says how many it found. The runs are saved in one write,
/// and a failure before that write leaves none.
///
/// The cap is the most runs one step stages. A query that matches more fails the step permanently
/// and stages nothing. Staging the first of them instead would leave the rest to a retry that may
/// pick a different first part when the order has ties, and a half-done sweep that looks finished is
/// harder to recover from than one that did not start: the operator raises the cap or narrows the
/// query and runs the step again, and every entry then goes through one definition of the set. The
/// saved query's own limit is not used. The step asks for one row more than its cap to learn whether
/// there are more. A query returns at most 1000 rows, and this step may read 1001 for that one
/// row, so a cap of 1000 stages up to 1000 entries and refuses 1001.
///
/// The step holds the target's definition lock from before it reads the target until the runs are
/// saved, as a delete or a manual start of that workflow does, and writes one audit row each time it
/// runs, naming the user a run on a clock acts as.
///
/// The step's outputs are counts, never an entry id: how many matched, were staged, were already
/// there, and were skipped because the entry was gone or did not meet the workflow's conditions.
/// The run record hides matched and skipped, which say how many entries the query's reader could
/// see, and shows the other two.
/// </remarks>
[WorkflowActionMetadata(
    Description = "Stage one run of another workflow for each entry a saved query finds",
    Group = WorkflowActionGroup.Flow,
    RequiredParameters = new[] { "Query", "Workflow" },
    OptionalParameters = new[] { "Cap" },
    SelfResolvedParameters = new[] { "Query", "Workflow", "Cap" },
    RequiredCapability = SystemCapabilities.RunWorkflows,
    ExampleJson = @"{""Type"":""ForEach"",""Parameters"":{""Query"":""open-time-entries"",""Workflow"":""close-time-entry"",""Cap"":""500""},""Capture"":[""staged"",""existing""]}"
)]
internal sealed class ForEachAction(
    IDocumentSession session,
    IContextQueryRunner runner,
    ITemplateVariableExtractor variables,
    IWorkflowRunQueue queue,
    ILogger<ForEachAction> logger) : IWorkflowAction
{
    private readonly StepQueryRunner _reads = new(session, runner, variables, logger, ForEachTargets.Type);

    public string Type => ForEachTargets.Type;

    /// <summary>Its run ids are made from the run, so doing the step again after a lost attempt stages nothing twice.</summary>
    public bool HonoursIdempotencyKey => true;

    public bool SafeInConfigTest => true;

    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct) =>
        Task.FromResult(WorkflowActionResult.PermanentFailure("A ForEach step runs with its context, so it reads as the user behind the run."));

    public async Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct)
    {
        // Runs staged by this step are the target's own runs, which the engine never undoes, so
        // there is nothing for an undo to do and it must not stage them a second time.
        if (context.Undoing) return WorkflowActionResult.Success();

        var (cap, capProblem) = ForEachTargets.ReadCap(context.Parameters.GetValueOrDefault(ForEachTargets.CapParameter));
        if (capProblem is not null) return WorkflowActionResult.PermanentFailure(capProblem);

        if (!Guid.TryParse(context.Parameters.GetValueOrDefault("RunId"), out var parent)
            || !Guid.TryParse(context.Parameters.GetValueOrDefault("WorkflowId"), out var parentWorkflow))
        {
            return WorkflowActionResult.PermanentFailure("A ForEach step needs the run it belongs to, and was not given one.");
        }

        // The runs are staged on this session, so it has to be the run's tenant as the query's is.
        if (!string.Equals(TenantScopes.SlugFor(session.TenantId), context.TenantId, StringComparison.Ordinal))
        {
            return WorkflowActionResult.PermanentFailure("The runs were not staged, because this step was not given the tenant of its run.");
        }

        // Held until the runs are saved. A delete of the target takes the same lock before it looks
        // for queued runs, so it either finishes first and the target is not found below, or waits
        // and then cancels the runs this step staged. Without it the runs could be saved a moment
        // after the delete committed, for a workflow that is gone.
        var targetId = await TargetIdAsync(context, ct);
        if (targetId is { } id) await WorkflowDefinitionLock.TakeAsync(session, id, ct);

        var (target, targetFailure) = await TargetAsync(context, parentWorkflow, ct);
        if (targetFailure is not null) return targetFailure;

        // One row past the cap, so a query with more than the cap is seen to have more. The run
        // may ask for that row even at the most a query returns.
        var probe = cap + 1;
        var ran = await _reads.RunAsync(context, shape: d => WithLimit(d, probe), ct, rowCeiling: probe);
        if (ran.Failure is not null) return ran.Failure;

        var (slug, definition, result) = (ran.Slug!, ran.Definition!, ran.Result!);
        if (!ForEachTargets.StartsFor(target!, definition.ContentType))
        {
            return WorkflowActionResult.PermanentFailure(
                $"The workflow '{target!.Name}' does not run on entries of type '{definition.ContentType}', which the query '{slug}' finds.");
        }

        if (result.Count > cap)
        {
            return WorkflowActionResult.PermanentFailure(OverCap(slug, cap));
        }

        return await StageAsync(context, slug, target!, result, parent, ct);
    }

    /// <summary>The id of the workflow the step names, when exactly one has that name, so its lock can be taken before it is read.</summary>
    private async Task<Guid?> TargetIdAsync(WorkflowContext context, CancellationToken ct)
    {
        var name = context.Parameters.GetValueOrDefault(ForEachTargets.WorkflowParameter)?.Trim();
        if (string.IsNullOrEmpty(name)) return null;

        var ids = await session.Query<WorkflowDefinition>().Where(w => w.Name == name).Select(w => w.Id).ToListAsync(ct);
        return ids.Count == 1 ? ids[0] : null;
    }

    private async Task<(WorkflowDefinition? Target, WorkflowActionResult? Failure)> TargetAsync(
        WorkflowContext context, Guid parentWorkflow, CancellationToken ct)
    {
        var name = context.Parameters.GetValueOrDefault(ForEachTargets.WorkflowParameter)?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return (null, WorkflowActionResult.PermanentFailure("No 'Workflow' parameter names the workflow to start."));
        }

        var found = await session.Query<WorkflowDefinition>().Where(w => w.Name == name).ToListAsync(ct);
        if (found.Count != 1)
        {
            return (null, WorkflowActionResult.PermanentFailure(found.Count == 0
                ? $"No workflow named '{name}' exists in this tenant."
                : $"{found.Count} workflows are named '{name}', so none was started."));
        }

        var target = found[0];
        if (target.Id == parentWorkflow)
        {
            return (null, WorkflowActionResult.PermanentFailure("A workflow cannot start itself."));
        }

        // Checked again here and not only when the parent was saved: the target may have been edited
        // since, and a fan-out that reaches another fan-out is how a step starts runs without a bound.
        if (ForEachTargets.TargetProblem(target) is { } problem)
        {
            return (null, WorkflowActionResult.PermanentFailure(problem));
        }

        // And the parent as it is stored now: its trigger can have been changed to one the target's
        // writes fire, which would make each run start the next.
        if (await session.LoadAsync<WorkflowDefinition>(parentWorkflow, ct) is { } parent
            && ForEachTargets.LoopProblem(parent, target) is { } loop)
        {
            return (null, WorkflowActionResult.PermanentFailure(loop));
        }

        if (target.Imported)
        {
            return (null, WorkflowActionResult.PermanentFailure($"The workflow '{name}': {ScheduledRunIdentity.ImportedWorkflowRefusal}"));
        }

        return target.Enabled
            ? (target, null)
            : (null, WorkflowActionResult.PermanentFailure($"The workflow '{name}' is switched off, so no run was staged. Switch it on and run this step again."));
    }

    private async Task<WorkflowActionResult> StageAsync(
        WorkflowContext context, string slug, WorkflowDefinition target, QueryResult result, Guid parent, CancellationToken ct)
    {
        var ids = result.Ids.Distinct().ToArray();
        var entries = ids.Length == 0 ? [] : await session.LoadManyAsync<barakoCMS.Models.Content>(ids, ct);

        // An entry gone since the query ran, or one the workflow's conditions do not match, is not
        // started: a manual start refuses it the same way. Counted, so the step does not read as
        // having done fewer than it was asked to for no reason.
        var chosen = entries
            .Where(e => e is not null && WorkflowConditions.Matches(target, e))
            .Select(e => (Entry: e, RunId: RunIdFor(parent, target.Id, e.Id)))
            .ToList();

        var staged = await queue.StageFanOutAsync(target, chosen, TriggerKeyFor(parent), ct, context.RunAs);
        var skipped = ids.Length - chosen.Count;

        // One row for each time the step ran, counts only: an entry id is data the run record hides.
        await AuditLog.RecordAsync(session, context.TenantId, "workflow.fan-out", actorUserId: context.RunAs, actorUsername: null,
            targetType: nameof(WorkflowDefinition), targetId: target.Id.ToString(),
            metadata: new Dictionary<string, object>
            {
                ["workflow"] = target.Name,
                ["parentRun"] = parent.ToString(),
                ["matched"] = ids.Length,
                ["staged"] = staged.Staged,
                ["existing"] = staged.AlreadyThere,
                ["skipped"] = skipped,
            }, ct: ct);
        await session.SaveChangesAsync(ct);

        logger.LogInformation(
            "ForEach step '{Slug}' staged {Staged} runs of workflow {WorkflowId}, found {Existing} already staged and skipped {Skipped}",
            slug, staged.Staged, target.Id, staged.AlreadyThere, skipped);

        var outputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["matched"] = Text(ids.Length),
            ["staged"] = Text(staged.Staged),
            ["existing"] = Text(staged.AlreadyThere),
            ["skipped"] = Text(skipped),
        };

        return WorkflowActionResult.Success(outputs) with
        {
            // No count of what the query found or skipped: the run record is read by people who may
            // not read those entries, and the run record shows this text.
            Note = $"{staged.Staged} staged and {staged.AlreadyThere} already staged, for the workflow '{target.Name}'.",
        };
    }

    /// <summary>The run of one workflow for one entry, made by one run of a ForEach. The same whoever asks, so a repeat finds it.</summary>
    internal static Guid RunIdFor(Guid parentRun, Guid targetWorkflow, Guid entry) =>
        DeterministicId.From($"fan-out-run:{parentRun:N}:{targetWorkflow:N}:{entry:N}");

    /// <summary>The key each staged run carries, so the runs one parent made can be found together.</summary>
    internal static string TriggerKeyFor(Guid parentRun) => $"fan-out:{parentRun:N}";

    private static string OverCap(string slug, int cap) =>
        $"Query '{slug}' matched more than the cap of {cap} entries, so no run was staged. "
        + $"Raise Cap (at most {ForEachTargets.MaxCap}) for the next run, or narrow the query and retry this step. A retry keeps the Cap this run was given.";

    private static QueryDefinition WithLimit(QueryDefinition saved, int limit)
    {
        // A copy through the same serializer the document is stored with, so a property added to the
        // definition later is copied without anybody remembering to. The saved one is not changed.
        var copy = JsonSerializer.Deserialize<QueryDefinition>(JsonSerializer.Serialize(saved))!;
        copy.Limit = limit;
        return copy;
    }

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);
}
