using System.Globalization;
using barakoCMS.Core.Interfaces;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>Writes down that an enrolled learner went to another section, and on what day.</summary>
internal static class SectionChange
{
    public const string NoLongerHere = "The learner is not enrolled any more, so the section stays the one they left from. Their grades are there.";

    /// <summary>What a new enrolment or a step may not carry: a move is a change of section and nothing else.</summary>
    public static void Keep(IContentHookContext context, EntryReader? before)
    {
        foreach (var field in new[] { SectionMoves.Day, SectionMoves.Before })
        {
            Put(context, field, before?.Text(field));
        }
    }

    public static IEnumerable<string> Record(IContentHookContext context, EntryReader before, EntryReader entry, EnrolmentStatus status, DateOnly today, (DateOnly First, DateOnly Last) year)
    {
        var (from, to) = (before.Reference("Section"), entry.Reference("Section"));
        var day = entry.Date(SectionMoves.Day);
        var moves = SectionMoves.Of(before).ToList();
        var corrects = from == to && moves.Count > 0 && day is not null && day != before.Date(SectionMoves.Day);
        Keep(context, before);
        if (from != to && status is EnrolmentStatus.Completed or EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped or EnrolmentStatus.Cancelled)
        {
            return [NoLongerHere];
        }

        if (status != EnrolmentStatus.Enrolled || from is not { } old || (from == to && !corrects))
        {
            return [];
        }

        if (corrects)
        {
            old = moves[^1].From;
            moves.RemoveAt(moves.Count - 1);
        }

        var came = moves.Count > 0 ? moves[^1].On : before.Date("EnrolledOn");
        // Without a day it is today, and never before they came.
        var on = from != to && day == before.Date(SectionMoves.Day) ? null : day;
        var moved = on ?? (came > today ? came.Value : today);
        if (moved < came)
        {
            return [$"Field '{SectionMoves.Day}' is before {came:yyyy-MM-dd}, the day the learner came to the section they leave."];
        }

        if (moved < year.First || moved > year.Last)
        {
            return [$"Field '{SectionMoves.Day}' is {moved:yyyy-MM-dd}, outside the school year, which is from {year.First:yyyy-MM-dd} to {year.Last:yyyy-MM-dd}."];
        }

        Put(context, SectionMoves.Day, moved.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Put(context, SectionMoves.Before, SectionMoves.Write([.. moves, new SectionMove(old, moved)]));
        return [];
    }

    private static void Put(IContentHookContext context, string field, string? value)
    {
        if (value is null)
        {
            context.Data.Remove(field);
        }
        else
        {
            context.Data[field] = value;
        }
    }
}
