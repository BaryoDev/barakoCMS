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
    /// its cap to learn whether there are more, through the run's own row ceiling, so a cap of 1000
    /// is a real 1000 and a query with 1001 rows is refused.
    /// </summary>
    public const int MaxCap = QueryDefinition.MaxLimit;

    public static bool IsForEach(WorkflowAction action) => string.Equals(action.Type, Type, StringComparison.Ordinal);

    /// <summary>Whether the workflow runs on a cron schedule, which starts it with no user behind its entry.</summary>
    public static bool RunsOnClock(WorkflowDefinition workflow) =>
        WorkflowTriggers.Events(workflow).Contains(WorkflowEvents.Schedule, StringComparer.Ordinal);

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

        if (RunsOnClock(target))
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
    /// <param name="whole">
    /// Every workflow the tenant will hold once this is saved, when the caller knows it: a
    /// configuration document names its targets and parents together, and the stored workflows say
    /// nothing about the ones the document is adding. Null reads the stored ones.
    /// </param>
    public static async Task<List<(string Field, string Message)>> RefusalsAsync(
        IQuerySession session, WorkflowDefinition workflow, IReadOnlyList<WorkflowDefinition>? whole, CancellationToken ct)
    {
        var found = new List<(string Field, string Message)>();
        var actions = workflow.Actions ?? [];
        List<WorkflowDefinition>? all = null;

        for (var i = 0; i < actions.Count; i++)
        {
            if (actions[i] is not { } action) continue;

            if (Everything(new WorkflowDefinition { Actions = [action] }).Skip(1).Any(IsForEach)
                || (action.Compensate is { } undo && string.Equals(undo.Type, Type, StringComparison.Ordinal)))
            {
                found.Add(($"actions[{i}]", "A ForEach step stages runs when its own run reaches it, so it is a step of the workflow and not part of a Conditional or a compensation."));
            }

            if (!IsForEach(action)) continue;

            all ??= await AllAsync(session, whole, ct);
            found.AddRange(await StepRefusalsAsync(session, workflow, all, action, $"actions[{i}]", ct));
        }

        if (HasForEach(workflow))
        {
            found.AddRange(await AsTargetAsync(session, workflow, whole, ct));
        }

        return found;
    }

    /// <summary>Whether the workflow has a ForEach step anywhere, a Conditional's branch and a compensation included.</summary>
    public static bool HasForEach(WorkflowDefinition workflow) => Everything(workflow).Any(IsForEach);

    /// <summary>Every workflow the tenant holds or will hold: the caller's whole set, or the stored ones.</summary>
    private static async Task<List<WorkflowDefinition>> AllAsync(
        IQuerySession session, IReadOnlyList<WorkflowDefinition>? whole, CancellationToken ct) =>
        whole is not null ? [.. whole] : [.. await session.Query<WorkflowDefinition>().ToListAsync(ct)];

    /// <summary>The name a ForEach step starts, or empty when it names none or names one by template.</summary>
    private static string TargetName(WorkflowAction action)
    {
        var name = action.Parameters?.GetValueOrDefault(WorkflowParameter)?.Trim() ?? "";
        return name.Contains("{{", StringComparison.Ordinal) ? "" : name;
    }

    private static async Task<List<(string Field, string Message)>> StepRefusalsAsync(
        IQuerySession session, WorkflowDefinition workflow, List<WorkflowDefinition> all,
        WorkflowAction action, string field, CancellationToken ct)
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

        var targets = all.Where(w => string.Equals(w.Name, name, StringComparison.Ordinal)).ToList();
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

        if (LoopProblem(workflow, target) is { } loop)
        {
            found.Add(($"{field}.parameters.{WorkflowParameter}", loop));
            return found;
        }

        if (await QueryTypeProblemAsync(session, target, slug, ct) is { } mismatch)
        {
            found.Add(($"{field}.parameters.{WorkflowParameter}", mismatch));
        }

        return found;
    }

    /// <summary>
    /// Left to the run when the query is not saved yet, as a Query step leaves it. When it is, its
    /// type has to be one the target starts for, or no run could be staged.
    /// </summary>
    private static async Task<string?> QueryTypeProblemAsync(
        IQuerySession session, WorkflowDefinition target, string slug, CancellationToken ct) =>
        slug.Length > 0 && Slugs.IsValid(slug)
            && await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == slug && q.DeletedAt == null, ct) is { } saved
            && !StartsFor(target, saved.ContentType)
            ? $"The workflow '{target.Name}' does not run on entries of type '{saved.ContentType}', which the query '{slug}' finds."
            : null;

    /// <summary>
    /// Why a workflow that fires on an event of an entry cannot start a target that writes entries
    /// of that type, or null. Nothing in the engine stops a workflow's own write from firing the
    /// workflows that listen for it, so a ForEach that starts runs which write what the parent fires
    /// on would start the next fan-out from each run, with nothing to stop it.
    /// </summary>
    /// <remarks>
    /// Every event but a manual start and a clock counts: a write can fire Created and Updated, a
    /// status change fires Published and Unpublished, a transition fires its own named event, and a
    /// delete fires Deleted.
    /// </remarks>
    internal static string? LoopProblem(WorkflowDefinition parent, WorkflowDefinition target)
    {
        var fires = WorkflowTriggers.Events(parent)
            .Where(e => !string.Equals(e, WorkflowEvents.Manual, StringComparison.Ordinal)
                && !string.Equals(e, WorkflowEvents.Schedule, StringComparison.Ordinal)
                && !e.StartsWith(ScheduleOffset.EventPrefix, StringComparison.Ordinal))
            .ToList();
        if (fires.Count == 0) return null;

        var parentTypes = WorkflowTriggers.ContentTypes(parent);
        var written = WorkflowSaveRights.Needs(target).Select(n => n.Type?.Trim() ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var shared = written.FirstOrDefault(t => t.Length > 0 && !t.Contains("{{", StringComparison.Ordinal)
            && parentTypes.Any(p => barakoCMS.Core.ContentTypeName.Same(p, t)));
        if (shared is not null)
        {
            return $"The workflow '{parent.Name}' fires on {string.Join(" or ", fires)} of '{shared}' entries, and the workflow '{target.Name}' that its ForEach step starts writes '{shared}' entries, "
                   + "so a run could start the next one. Start a workflow that does not write the type this one fires on.";
        }

        return written.Any(t => t.Length == 0 || t.Contains("{{", StringComparison.Ordinal))
            ? $"The workflow '{parent.Name}' fires on {string.Join(" or ", fires)} of its entries, and the workflow '{target.Name}' that its ForEach step starts writes entries of a type it does not name, "
              + "so it could write the type this one fires on and each run could start the next. Name the type the workflow writes."
            : null;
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
    /// A workflow that other workflows start with a ForEach has to stay one they can start: no
    /// ForEach of its own (definitions stay flat), no clock, nothing that reads the event that
    /// fires it, and no write to the type a parent fires on. The step that targets it would fail at
    /// its first run, or loop; saying so when this is saved is cheaper.
    /// </summary>
    internal static async Task<List<(string Field, string Message)>> AsTargetAsync(
        IQuerySession session, WorkflowDefinition workflow, IReadOnlyList<WorkflowDefinition>? whole, CancellationToken ct)
    {
        var found = new List<(string Field, string Message)>();
        foreach (var other in await AllAsync(session, whole, ct))
        {
            if ((workflow.Id != Guid.Empty && other.Id == workflow.Id) || string.Equals(other.Name, workflow.Name, StringComparison.Ordinal)) continue;

            if (!(other.Actions ?? []).Any(a => a is not null && IsForEach(a)
                    && string.Equals(TargetName(a), workflow.Name, StringComparison.Ordinal)))
            {
                continue;
            }

            if (HasForEach(workflow))
            {
                found.Add(("actions", $"The workflow '{other.Name}' has a ForEach step that starts this workflow, and a workflow a ForEach starts cannot have one."));
            }
            else if (TargetProblem(workflow) is { } problem)
            {
                found.Add(("actions", $"The workflow '{other.Name}' has a ForEach step that starts this workflow. {problem}"));
            }
            else if (LoopProblem(other, workflow) is { } loop)
            {
                found.Add(("actions", loop));
            }
        }

        return found;
    }

    /// <summary>
    /// The workflows with a ForEach step that starts the one named, for a delete or a rename to
    /// refuse. Read from the stored definitions.
    /// </summary>
    internal static async Task<List<string>> ParentsOfAsync(
        IQuerySession session, string name, Guid except, CancellationToken ct) =>
        [.. (await session.Query<WorkflowDefinition>().ToListAsync(ct))
            .Where(w => w.Id != except
                && (w.Actions ?? []).Any(a => a is not null && IsForEach(a) && string.Equals(TargetName(a), name, StringComparison.Ordinal)))
            .Select(w => w.Name)
            .Order(StringComparer.Ordinal)];

    /// <summary>The sentence that refuses a delete or a rename of a workflow some ForEach starts, naming the parents.</summary>
    internal static string StartedByRefusal(string name, IReadOnlyList<string> parents, string verb) =>
        $"The workflow '{name}' cannot be {verb}: a ForEach step of {string.Join(", ", parents.Select(p => $"'{p}'"))} starts it. "
        + "Change that step first.";

    /// <summary>The names of the workflows this one starts with a ForEach, each once.</summary>
    internal static List<string> TargetsOf(WorkflowDefinition workflow) =>
        [.. (workflow.Actions ?? []).Where(a => a is not null && IsForEach(a)).Select(TargetName).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal)];
}
