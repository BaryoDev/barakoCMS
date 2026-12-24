using System.Globalization;

namespace PhSchool.Module.Mapping;

/// <summary>A section a learner was in before, and the first day they were in the next one.</summary>
internal sealed record SectionMove(Guid From, DateOnly On);

/// <param name="FromAnother">The learner came from another section of the school.</param>
/// <param name="ToAnother">The learner went on to another section of the school.</param>
internal sealed record SectionStay(DateOnly First, DateOnly? Last, bool FromAnother, bool ToAnother)
{
    /// <summary>
    /// Whether work given on a day was this learner's to do. A learner may be enrolled in the records later than in
    /// the room, so what was given before their first section has them is theirs until somebody excuses it.
    /// </summary>
    public bool Covers(DateOnly day) => (!FromAnother || day >= First) && (Last is null || day <= Last);
}

/// <summary>
/// The sections an enrolment was in before the one it names now. They are kept on the enrolment, so its old
/// sections can still list the learner and say since when they are gone.
/// </summary>
internal static class SectionMoves
{
    /// <summary>The first day in the section the learner is in now. Whoever moves a learner may say it.</summary>
    public const string Day = "MovedOn";

    /// <summary>Written by the server only.</summary>
    public const string Before = "SectionsBefore";

    /// <summary>What an enrolment that was once in a section has in <see cref="Before"/>.</summary>
    public static string Mention(Guid section) => $"%{section}|%";

    public static IReadOnlyList<SectionMove> Of(EntryReader enrolment) =>
        enrolment.Text(Before) is { } text
            ? [.. text.Split(';').Select(m => m.Split('|')).Select(m => m is [var id, var day] && Guid.TryParse(id, out var from) && EntryReader.TryDate(day, out var on)
                ? new SectionMove(from, on)
                : throw enrolment.Unreadable(Before, "is not a list of sections and days"))]
            : [];

    /// <summary>Since when the learner is gone from a section they are not in now, or null when they were never in it as far as anybody recorded.</summary>
    public static DateOnly? LeftOn(EntryReader enrolment, Guid section) => Of(enrolment).LastOrDefault(m => m.From == section)?.On;

    /// <summary>The same up to the day before the learner was gone from the school.</summary>
    public static IReadOnlyList<SectionStay> StaysIn(EntryReader enrolment, Guid section) => StaysIn(enrolment, section, enrolment.Date("LeftOn")?.AddDays(-1));

    /// <summary>When the learner was in a section. The last day is null while they are there. None when nobody recorded it.</summary>
    /// <param name="enrolment">The enrolment.</param>
    /// <param name="section">The section asked about.</param>
    /// <param name="leftOn">The last day in the school, or null.</param>
    public static IReadOnlyList<SectionStay> StaysIn(EntryReader enrolment, Guid section, DateOnly? leftOn)
    {
        var moves = Of(enrolment);
        if (enrolment.Date("EnrolledOn") is not { } from)
        {
            return [];
        }

        var stays = new List<SectionStay>();
        for (var i = 0; i <= moves.Count; i++)
        {
            var isLast = i == moves.Count;
            var first = i == 0 ? from : moves[i - 1].On;
            // The day of a move is the first one in the next section.
            var last = isLast ? leftOn : moves[i].On.AddDays(-1);
            if ((isLast ? enrolment.Reference("Section") : moves[i].From) == section && (last is null || last >= first))
            {
                stays.Add(new SectionStay(first, last, i > 0, !isLast));
            }
        }

        return stays;
    }

    public static string Write(IEnumerable<SectionMove> moves) =>
        string.Join(';', moves.Select(m => $"{m.From}|{m.On.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"));
}
