using System.Globalization;
using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// What a ForEach step may name, checked when a workflow is saved and again when the step runs.
/// </summary>
/// <remarks>
/// A ForEach stages one run of another workflow for each entry a saved query finds. The target is a
/// workflow of the same tenant, named by its name (the key a configuration document uses). It runs
/// as a manual start does: for one entry, with no event of its own. So a target that has to be fired
/// by a clock or a transition, or that has a ForEach itself, is refused. The second keeps a
/// definition flat: a fan-out cannot start another fan-out, so how many runs one step can cause is
/// bounded by its cap and never multiplied.
/// </remarks>
internal static class ForEachTargets
{
    public const string Type = "ForEach";

    /// <summary>The saved query's slug, the parameter the Query step uses too.</summary>
    public const string QueryParameter = barakoCMS.Features.Workflows.Actions.StepQueryRunner.SlugParameter;

    public const string WorkflowParameter = "Workflow";

    public const string CapParameter = "Cap";

    /// <summary>How many runs a step stages when it names no cap.</summary>
    public const int DefaultCap = 1000;

    /// <summary>
    /// The most a cap can be: the most rows a saved query returns. The step reads one row more than
    /// its cap to learn whether there are more, and a query cannot return that row at this cap, so
    /// a result that fills it is treated as possibly cut and refused.
    /// </summary>
    public const int MaxCap = QueryDefinition.MaxLimit;

    public static bool IsForEach(WorkflowAction action) => string.Equals(action.Type, Type, StringComparison.Ordinal);

    /// <summary>The cap a step names, or why it is not one. A missing or blank cap is the default.</summary>
    public static (int Cap, string? Problem) ReadCap(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (DefaultCap, null);

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var cap) && cap is >= 1 and <= MaxCap
            ? (cap, null)
            : (0, $"Cap must be a whole number from 1 to {MaxCap}.");
    }

    /// <summary>Why a workflow cannot be the target of a ForEach, or null when it can.</summary>
    public static string? TargetProblem(WorkflowDefinition target)
    {
        if (Everything(target).Any(IsForEach))
        {
            return $"The workflow '{target.Name}' has a ForEach step. A workflow a ForEach starts cannot have one, so definitions stay flat.";
        }

        if (WorkflowTriggers.Events(target).Contains(WorkflowEvents.Schedule, StringComparer.Ordinal))
        {
            return $"The workflow '{target.Name}' runs on a clock and has no entry, so it cannot be started for an entry.";
        }

        var values = Everything(target).SelectMany(a => (IEnumerable<string?>?)a.Parameters?.Values ?? []).ToList();
        if (TemplateExpression.Needs(values).Transition
            || values.Any(v => v is not null && (v.Contains("schedule.at", StringComparison.Ordinal) || v.Contains("schedule.previousAt", StringComparison.Ordinal))))
        {
            return $"The workflow '{target.Name}' reads the transition or schedule that fires it, which a run started for an entry does not have.";
        }

        return null;
    }

    /// <summary>
    /// What is wrong with the ForEach steps of a workflow that is being saved, each with the field it
    /// is about. Empty when it has none or all are sound.
    /// </summary>
    public static async Task<List<(string Field, string Message)>> RefusalsAsync(
        IQuerySession session, WorkflowDefinition workflow, CancellationToken ct)
    {
        var found = new List<(string Field, string Message)>();
        var actions = workflow.Actions ?? [];

        for (var i = 0; i < actions.Count; i++)
        {
            if (actions[i] is not { } action) continue;

            if (Everything(new WorkflowDefinition { Actions = [action] }).Skip(1).Any(IsForEach)
                || (action.Compensate is { } undo && string.Equals(undo.Type, Type, StringComparison.Ordinal)))
            {
                found.Add(($"actions[{i}]", "A ForEach step stages runs when its own run reaches it, so it is a step of the workflow and not part of a Conditional or a compensation."));
            }

            if (IsForEach(action)) found.AddRange(await StepRefusalsAsync(session, workflow, action, $"actions[{i}]", ct));
        }

        if (Everything(workflow).Any(IsForEach))
        {
            found.AddRange(await TargetedByRefusalsAsync(session, workflow, ct));
        }

        return found;
    }

    private static async Task<List<(string Field, string Message)>> StepRefusalsAsync(
        IQuerySession session, WorkflowDefinition workflow, WorkflowAction action, string field, CancellationToken ct)
    {
        var found = new List<(string Field, string Message)>();
        var parameters = action.Parameters ?? [];
        var name = parameters.GetValueOrDefault(WorkflowParameter)?.Trim() ?? "";
        var slug = parameters.GetValueOrDefault(QueryParameter)?.Trim() ?? "";

        var (_, capProblem) = ReadCap(parameters.GetValueOrDefault(CapParameter));
        if (capProblem is not null) found.Add(($"{field}.parameters.{CapParameter}", capProblem));

        // Plain names. The step never fills either from entry data, so a template here is a name
        // that would be looked up as written and never found.
        if (name.Contains("{{", StringComparison.Ordinal) || slug.Contains("{{", StringComparison.Ordinal))
        {
            found.Add(($"{field}.parameters", "The workflow and the query a ForEach names are plain names, never a template."));
            return found;
        }

        if (name.Length == 0 || slug.Length == 0) return found;

        if (!Slugs.IsValid(slug))
        {
            found.Add(($"{field}.parameters.{QueryParameter}", "The query is a saved query name: lowercase letters, digits and hyphens."));
        }

        var targets = (await session.Query<WorkflowDefinition>().Where(w => w.Name == name).ToListAsync(ct)).ToList();
        if (targets.Count == 0)
        {
            found.Add(($"{field}.parameters.{WorkflowParameter}", $"No workflow named '{name}' exists in this tenant."));
            return found;
        }

        if (targets.Count > 1)
        {
            found.Add(($"{field}.parameters.{WorkflowParameter}", $"{targets.Count} workflows are named '{name}'. Rename all but one first."));
            return found;
        }

        var target = targets[0];
        if (string.Equals(target.Name, workflow.Name, StringComparison.Ordinal) || (workflow.Id != Guid.Empty && target.Id == workflow.Id))
        {
            found.Add(($"{field}.parameters.{WorkflowParameter}", "A workflow cannot start itself."));
            return found;
        }

        if (TargetProblem(target) is { } problem)
        {
            found.Add(($"{field}.parameters.{WorkflowParameter}", problem));
            return found;
        }

        // Left to the run when the query is not saved yet, as a Query step leaves it. When it is,
        // its type has to be one the target starts for, or no run could be staged.
        if (slug.Length > 0 && Slugs.IsValid(slug)
            && await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == slug && q.DeletedAt == null, ct) is { } saved
            && !StartsFor(target, saved.ContentType))
        {
            found.Add(($"{field}.parameters.{WorkflowParameter}",
                $"The workflow '{name}' does not run on entries of type '{saved.ContentType}', which the query '{slug}' finds."));
        }

        return found;
    }

    /// <summary>
    /// Every action of a workflow, those in a Conditional and each compensation included, read from
    /// copies so an action with no parameters or a null entry in a request does not throw. A
    /// definition being validated is whatever the caller sent.
    /// </summary>
    private static IEnumerable<WorkflowAction> Everything(WorkflowDefinition workflow) =>
        WorkflowSaveRights.Flatten(new WorkflowDefinition
        {
            Actions = [.. (workflow.Actions ?? []).Where(a => a is not null).Select(a => new WorkflowAction
            {
                Type = a.Type ?? string.Empty,
                Parameters = a.Parameters ?? [],
                Compensate = a.Compensate is null ? null : new WorkflowCompensation { Type = a.Compensate.Type ?? string.Empty, Parameters = a.Compensate.Parameters ?? [] },
            })],
        });

    /// <summary>Whether the workflow lists this content type among those it runs for.</summary>
    public static bool StartsFor(WorkflowDefinition workflow, string contentType) =>
        WorkflowTriggers.ContentTypes(workflow).Any(t => barakoCMS.Core.ContentTypeName.Same(t, contentType));

    /// <summary>
    /// A workflow that is being saved with a ForEach of its own cannot also be the target of one, or
    /// the definitions would no longer be flat. The step that targets it would fail at its first run;
    /// saying so here is cheaper.
    /// </summary>
    private static async Task<List<(string Field, string Message)>> TargetedByRefusalsAsync(
        IQuerySession session, WorkflowDefinition workflow, CancellationToken ct)
    {
        var found = new List<(string Field, string Message)>();
        foreach (var other in await session.Query<WorkflowDefinition>().ToListAsync(ct))
        {
            if (other.Id == workflow.Id || string.Equals(other.Name, workflow.Name, StringComparison.Ordinal)) continue;

            if ((other.Actions ?? []).Any(a => a is not null && IsForEach(a)
                    && string.Equals(a.Parameters?.GetValueOrDefault(WorkflowParameter)?.Trim(), workflow.Name, StringComparison.Ordinal)))
            {
                found.Add(("actions", $"The workflow '{other.Name}' has a ForEach step that starts this workflow, and a workflow a ForEach starts cannot have one."));
            }
        }

        return found;
    }
}
