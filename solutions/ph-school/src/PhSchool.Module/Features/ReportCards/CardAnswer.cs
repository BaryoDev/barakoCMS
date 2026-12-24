#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using PhSchool.Module.Grading;
using PhSchool.Rules.Grading.ReportCard;

namespace PhSchool.Module.Features.ReportCards;

/// <summary>What a report card prints. An empty text is a blank on it, and <c>Notes</c> says why. The LRN is on the file and not here.</summary>
/// <param name="Edition">The version and the day it was issued, as it is printed. Null on a draft.</param>
/// <param name="Replaces">Which card this one replaces, from the second one on.</param>
internal sealed record CardAnswer(
    string Title, string Name, string DisplayName, string Section, int GradeLevel, string SchoolYear, int ThroughTerm, IReadOnlyList<CardRow> Rows,
    string GeneralAverage, string Remark, IReadOnlyList<TermAttendance> Attendance, IReadOnlyList<string> Notes, string Comment, string? Edition, string? Replaces)
{
    public static CardAnswer From(IssuedCard card) => new(
        ReportCard.Title, card.ReportName, card.DisplayName, card.Section, card.GradeLevel, $"{card.SchoolYear}-{card.SchoolYear + 1}", card.ThroughTerm,
        card.Rows, card.GeneralAverage, card.Remark, card.Attendance, card.Notes, card.Comment, card.Stamp?.Edition, card.Stamp?.Replaced);
}
