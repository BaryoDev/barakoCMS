using System.Globalization;

namespace PhSchool.Module.Mapping;

/// <summary>A section a learner was in before, and the first day they were in the next one.</summary>
internal sealed record SectionMove(Guid From, DateOnly On);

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

    public static string Write(IEnumerable<SectionMove> moves) =>
        string.Join(';', moves.Select(m => $"{m.From}|{m.On.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"));
}
