using System.Globalization;
using barakoCMS.Core.Interfaces;
using PhSchool.Module.Features;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>Writes down that an enrolled learner went to another section, and on what day.</summary>
internal static class SectionChange
{
    public const string NoLongerHere = "The learner is not enrolled any more, so the section stays the one they left from. Their grades are there.";

    /// <summary>
    /// An older version put back, or a save that leaves the day out, would end the stay on a day nobody chose, and
    /// the attendance and scores of the section would be of a learner who was never there.
    /// </summary>
    public const string SayTheDay = "This learner moved between sections before, and that is not undone. Make a new move: name the section and, in 'MovedOn', the first day the learner is in it.";

    /// <summary>What a new enrolment or a step may not carry: a move is a change of section and nothing else.</summary>
    public static void Keep(IContentHookContext context, EntryReader? before)
    {
        foreach (var field in new[] { SectionMoves.Day, SectionMoves.Before })
        {
            Put(context, field, before?.Text(field));
        }
    }

    /// <param name="context">The write.</param>
    /// <param name="before">The enrolment as it is stored.</param>
    /// <param name="entry">The enrolment as it was sent.</param>
    /// <param name="status">Its status.</param>
    /// <param name="nothingThere">Whether the section the learner leaves has no attendance, score or rating of them.</param>
    /// <param name="today">Today where the school is.</param>
    /// <param name="year">The days a learner may move on.</param>
    public static IEnumerable<string> Record(
        IContentHookContext context, EntryReader before, EntryReader entry, EnrolmentStatus status, bool nothingThere, DateOnly today, (DateOnly First, DateOnly Last) year)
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

        if (from != to && moves.Count > 0 && (day is null || day == before.Date(SectionMoves.Day)))
        {
            // On the day itself, with nothing recorded there, it was the wrong section and not a stay in it.
            if (moves[^1].On < today || !nothingThere)
            {
                return [SayTheDay];
            }

            if (moves[^1].From == to)
            {
                moves.RemoveAt(moves.Count - 1);
                Put(context, SectionMoves.Day, moves.Count == 0 ? null : Written(moves[^1].On));
                Put(context, SectionMoves.Before, moves.Count == 0 ? null : SectionMoves.Write(moves));
            }

            return [];
        }

        var came = moves.Count > 0 ? moves[^1].On : before.Date("EnrolledOn");
        // Without a day it is today, and never before they came.
        var on = from != to && day == before.Date(SectionMoves.Day) ? null : day;
        var moved = on ?? (came > today ? came.Value : today);
        if (moved < came)
        {
            return [$"Field '{SectionMoves.Day}' is before {came?.InWords()}, the day the learner came to the section they leave."];
        }

        if (moved < year.First || moved > year.Last)
        {
            return [$"Field '{SectionMoves.Day}' is {moved.InWords()}, outside the school year, which is from {year.First.InWords()} to {year.Last.InWords()}."];
        }

        Put(context, SectionMoves.Day, Written(moved));
        Put(context, SectionMoves.Before, SectionMoves.Write([.. moves, new SectionMove(old, moved)]));
        return [];
    }

    private static string Written(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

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
