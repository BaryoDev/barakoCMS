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
internal sealed class EntryStateWaitTrigger(IQuerySession session) : IWorkflowWaitTrigger
{
    public const string KindName = "EntryState";

    public const string StateParameter = "State";
    public const string TargetParameter = "Target";
    public const string ContentTypeParameter = "ContentType";

    public string Kind => KindName;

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

        if (NamesAnotherEntry(Get(parameters, TargetParameter)) && string.IsNullOrWhiteSpace(Get(parameters, ContentTypeParameter)))
        {
            errors.Add($"{ContentTypeParameter} is required when {TargetParameter} names another entry, and the entry has to be of that type.");
        }

        return errors;
    }

    private static string? Get(IReadOnlyDictionary<string, string> parameters, string name) =>
        parameters.TryGetValue(name, out var value) ? value : null;

    private static bool NamesAnotherEntry(string? target) =>
        !string.IsNullOrWhiteSpace(target) && !string.Equals(target.Trim(), "subject", StringComparison.OrdinalIgnoreCase);

    public async Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct)
    {
        var parameters = context.Parameters;
        var state = Get(parameters, StateParameter)?.Trim();

        if (string.IsNullOrEmpty(state))
        {
            return WorkflowWaitTarget.Refused($"{StateParameter} is required.");
        }

        var target = context.Content;
        var raw = Get(parameters, TargetParameter);

        if (NamesAnotherEntry(raw))
        {
            if (!Guid.TryParse(raw, out var id)) return WorkflowWaitTarget.Refused("Target is not an id.");

            target = await session.LoadAsync<barakoCMS.Models.Content>(id, ct);
            if (target is null) return WorkflowWaitTarget.Refused("Target does not exist.");

            var type = Get(parameters, ContentTypeParameter);
            if (!string.Equals(target.ContentType, type?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return WorkflowWaitTarget.Refused($"Target is not a '{type}' entry.");
            }

            // Both null counts as the same branch, as the Transition step reads it.
            if (target.BranchId != context.Content.BranchId) return WorkflowWaitTarget.Refused("Target belongs to another branch.");
        }
        else if (context.Content is ErasedContent)
        {
            return WorkflowWaitTarget.Refused("The entry was erased, so there is nothing to wait on.");
        }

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
