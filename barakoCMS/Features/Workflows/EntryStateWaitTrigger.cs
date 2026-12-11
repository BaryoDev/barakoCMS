using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// The wait trigger core ships: an entry reaches a lifecycle state. <c>Until</c> is
/// <c>EntryState</c>, <c>State</c> names the state, and <c>Target</c> names the entry as a
/// Transition step does, the entry the run is about unless it says otherwise.
/// </summary>
/// <remarks>
/// The wait is parked on the entry's id, so a transition of that entry finds it by one indexed read.
/// <c>WorkflowProjection</c> signals it from the <c>ContentTransitioned</c> event, with the event's
/// time, so an event the daemon reads late does not resume a wait that began after it.
/// </remarks>
internal sealed class EntryStateWaitTrigger(IQuerySession session, IPermissionResolver? permissions = null) : IWorkflowWaitTrigger
{
    public const string KindName = "EntryState";

    /// <summary>What a Target the step cannot wait on is told, for every reason.</summary>
    internal const string NotAnEntry = WaitTargets.NotAnEntry;

    public const string StateParameter = "State";
    public const string TargetParameter = WaitTargets.TargetParameter;
    public const string ContentTypeParameter = WaitTargets.ContentTypeParameter;

    public string Kind => KindName;

    public bool ChecksCurrentState => true;

    /// <summary>The key a wait on this entry is parked under, and a signal for it names.</summary>
    public static string KeyOf(Guid entryId) => entryId.ToString("N");

    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> parameters) => Check(parameters);

    /// <summary>The refusals for these parameters, which need no session.</summary>
    internal static IReadOnlyList<string> Check(IReadOnlyDictionary<string, string> parameters)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(Get(parameters, StateParameter)))
        {
            errors.Add($"{StateParameter} is required when Until is {KindName}.");
        }

        errors.AddRange(WaitTargets.Check(parameters));

        return errors;
    }

    private static string? Get(IReadOnlyDictionary<string, string> parameters, string name) =>
        WaitTargets.Get(parameters, name);

    public async Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct)
    {
        var parameters = context.Parameters;
        var state = Get(parameters, StateParameter)?.Trim();

        if (string.IsNullOrEmpty(state))
        {
            return WorkflowWaitTarget.Refused($"{StateParameter} is required.");
        }

        var (target, problem) = await WaitTargets.ResolveAsync(session, permissions, context, ct);
        if (target is null) return WorkflowWaitTarget.Refused(problem!);

        var lifecycle = (await session.Query<ContentTypeDefinition>().FirstNamedAsync(target.ContentType, ct))?.Lifecycle;
        if (lifecycle is null) return WorkflowWaitTarget.Refused($"'{target.ContentType}' declares no lifecycle.");

        var declared = lifecycle.States.FirstOrDefault(s => string.Equals(s, state, StringComparison.OrdinalIgnoreCase));
        if (declared is null) return WorkflowWaitTarget.Refused($"'{target.ContentType}' declares no state named '{state}'.");

        return WorkflowWaitTarget.Of(KeyOf(target.Id), $"an entry of type '{target.ContentType}' to reach the state '{declared}'", declared);
    }

    public async Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct)
    {
        if (!Guid.TryParseExact(wait.Key, "N", out var id) || wait.Expect is null) return false;

        var entry = await session.LoadAsync<barakoCMS.Models.Content>(id, ct);
        if (entry is null) return false;

        // An entry with no stored state is in the type's initial state, as the transition reads it.
        var state = entry.LifecycleState
            ?? (await session.Query<ContentTypeDefinition>().FirstNamedAsync(entry.ContentType, ct))?.Lifecycle?.InitialState;

        return string.Equals(state, wait.Expect, StringComparison.OrdinalIgnoreCase);
    }
}
