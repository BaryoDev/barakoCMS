using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// Which entry a Wait step watches: the one the run is about, or another by id and type. The core wait
/// triggers share it, so the one answer for a target they cannot wait on, the branch check and the read
/// check of the user the run acts as cannot drift apart.
/// </summary>
internal static class WaitTargets
{
    /// <summary>What a Target the step cannot wait on is told, for every reason.</summary>
    internal const string NotAnEntry = "Target is not an entry this step can wait on.";

    public const string TargetParameter = "Target";
    public const string ContentTypeParameter = "ContentType";

    public static string? Get(IReadOnlyDictionary<string, string> parameters, string name) =>
        parameters.TryGetValue(name, out var value) ? value : null;

    public static bool NamesAnotherEntry(string? target) =>
        !string.IsNullOrWhiteSpace(target) && !string.Equals(target.Trim(), "subject", StringComparison.OrdinalIgnoreCase);

    /// <summary>The refusals for <c>Target</c> and <c>ContentType</c>, which need no session.</summary>
    public static IEnumerable<string> Check(IReadOnlyDictionary<string, string> parameters)
    {
        if (NamesAnotherEntry(Get(parameters, TargetParameter)) && string.IsNullOrWhiteSpace(Get(parameters, ContentTypeParameter)))
        {
            yield return $"{ContentTypeParameter} is required when {TargetParameter} names another entry, and the entry has to be of that type.";
        }
    }

    /// <summary>The entry the step watches, or the reason it cannot wait on one.</summary>
    public static async Task<(barakoCMS.Models.Content? Entry, string? Problem)> ResolveAsync(
        IQuerySession session, IPermissionResolver? permissions, WorkflowContext context, CancellationToken ct)
    {
        var parameters = context.Parameters;
        var raw = Get(parameters, TargetParameter);

        if (NamesAnotherEntry(raw))
        {
            // One answer for every reason, so what a step says about a target tells its author nothing
            // about an entry they cannot read: not that it exists, not its type, not its branch. The
            // save needs the read right on ContentType (WorkflowSaveRights), and a run on a clock that
            // acts as a person is held to that person's right here.
            if (!Guid.TryParse(raw, out var id)) return (null, NotAnEntry);

            var target = await session.LoadAsync<barakoCMS.Models.Content>(id, ct);
            if (target is null) return (null, NotAnEntry);

            var type = Get(parameters, ContentTypeParameter);
            if (!string.Equals(target.ContentType, type?.Trim(), StringComparison.OrdinalIgnoreCase)) return (null, NotAnEntry);

            // Both null counts as the same branch, as the Transition step reads it.
            if (target.BranchId != context.Content.BranchId) return (null, NotAnEntry);

            if (context.RunAs is { } actor)
            {
                var user = await session.LoadAsync<User>(actor, ct);
                if (user is null || permissions is null
                    || !await permissions.CanPerformActionAsync(user, target.ContentType, "read", target, ct))
                {
                    return (null, NotAnEntry);
                }
            }

            return (target, null);
        }

        if (context.Content is ErasedContent)
        {
            return (null, "The entry was erased, so there is nothing to wait on.");
        }

        if (context.Content.Id == Guid.Empty)
        {
            // A run started by a clock has no entry. Parked on an all zero key it would wait for ever.
            return (null, "This run has no entry, so Target has to name one.");
        }

        return (context.Content, null);
    }
}
