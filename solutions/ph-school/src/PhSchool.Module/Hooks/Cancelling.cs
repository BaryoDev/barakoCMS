using barakoCMS.Core.Interfaces;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>An excuse, a grade from another school, a decision or a remedial mark that was a mistake. The entry stays and counts for nothing.</summary>
internal static class Cancelling
{
    public const string Flag = "Cancelled";
    public const string Reason = "CancelReason";

    /// <summary>Whether the entry stands. The reason for a cancellation goes when the entry is used again.</summary>
    public static bool Stands(IContentHookContext context, EntryReader entry)
    {
        if (entry.YesNo(Flag) == true)
        {
            return false;
        }

        context.Data.Remove(Reason);
        return true;
    }
}
