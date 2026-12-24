#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading.ReportCard;

/// <summary>Attendance of one term. A null is not recorded yet, which is not the same as 0.</summary>
public sealed record TermAttendance(int Term, decimal? ClassDays, decimal? Present, decimal? Absent, int? Late);

/// <summary>A numerical learning area. A part of an area such as MAPEH is set under it and has no remark of its own.</summary>
public sealed record GradeLine(
    string LearningArea, IReadOnlyList<TermMark> Terms, FinalGradeResult? Final = null, bool IsPart = false);

/// <summary>Everything that goes on one card. Nothing is computed from it but what the card itself prints.</summary>
/// <param name="ThroughTerm">The card is issued after each term, so this is 1, 2 or 3.</param>
/// <param name="GeneralAverage">Null until the year ends, or while it cannot be worked out.</param>
/// <param name="Promotion">Printed as a remark only when it is final.</param>
public sealed record NumericalCardInput(
    School School,
    Learner Learner,
    Section Section,
    int ThroughTerm,
    IReadOnlyList<GradeLine> Lines,
    IReadOnlyList<TermAttendance> Attendance,
    GeneralAverageResult? GeneralAverage = null,
    PromotionResult? Promotion = null,
    string? SchoolHeadName = null,
    string? Comment = null);

public sealed record DescriptiveCardInput(
    School School,
    Learner Learner,
    Section Section,
    int ThroughTerm,
    IReadOnlyList<DescriptiveRecord> Lines,
    IReadOnlyList<TermAttendance> Attendance,
    string? SchoolHeadName = null,
    string? Comment = null);

/// <summary>One printed row. An empty text is a blank cell.</summary>
public sealed record CardRow(string Area, IReadOnlyList<string> Terms, string Final, string Descriptor, string Remark);

/// <summary>A card that is ready to draw. It holds what is printed, with the reasons for every blank in <c>Notes</c>.</summary>
public sealed record ReportCard(
    bool IsDescriptive,
    string ReportName,
    School School,
    Learner Learner,
    Section Section,
    int ThroughTerm,
    IReadOnlyList<CardRow> Rows,
    string GeneralAverage,
    IReadOnlyList<TermAttendance> Attendance,
    IReadOnlyList<string> Notes,
    string Remark,
    string Legend,
    string SchoolHeadName,
    string Comment)
{
    public const string Title = "Report card (school layout, not the official SF9)";
}
