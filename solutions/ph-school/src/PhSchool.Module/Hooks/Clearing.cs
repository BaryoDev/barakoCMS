using barakoCMS.Core.Interfaces;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>
/// A score, a mark or a rating that was taken back. The entry stays with the value it had, why, by whom and when,
/// and counts for nothing until a value is entered again.
/// </summary>
internal static class Clearing
{
    public const string Flag = "Cleared";
    public const string Reason = "ClearReason";
    public const string By = "ClearedBy";
    public const string At = "ClearedAt";

    public const string AlreadyCleared = "It is already cleared. Enter a value to use it again.";

    public static bool IsCleared(EntryReader entry) => entry.YesNo(Flag) == true;

    /// <summary>Holds a save to the way an entry is cleared, and writes who and when, which are never the caller's to say.</summary>
    public static IReadOnlyList<string> Apply(IContentHookContext context, EntryReader entry, string now, params string[] values)
    {
        if (!IsCleared(entry))
        {
            foreach (var field in new[] { Flag, Reason, By, At })
            {
                context.Data.Remove(field);
            }

            return [];
        }

        if (context.Existing is not { } held)
        {
            return ["A new entry cannot be cleared."];
        }

        var before = new EntryReader(entry.EntryId, entry.ContentType, held);
        if (IsCleared(before))
        {
            return new[] { Reason, By, At }.Concat(values).All(f => before.SameAs(entry, f)) ? [] : [AlreadyCleared];
        }

        if (!values.All(f => before.SameAs(entry, f)))
        {
            return ["Clear it as it is. The value it had stays readable."];
        }

        if (string.IsNullOrWhiteSpace(entry.Text(Reason)))
        {
            return [$"Field '{Reason}' says why it is cleared."];
        }

        context.Data[By] = context.UserId.ToString();
        context.Data[At] = now;
        return [];
    }
}
