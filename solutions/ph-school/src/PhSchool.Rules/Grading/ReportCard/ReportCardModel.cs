#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading.ReportCard;

/// <summary>Attendance of one term. A null is not recorded yet, which is not the same as 0.</summary>
public sealed record TermAttendance(int Term, decimal? ClassDays, decimal? Present, decimal? Absent, int? Late);

/// <summary>
/// The term grades of one learning area. The card works out everything else. An area graded in parts, such as
/// MAPEH, has no term grades of its own: its parts are the lines under it.
/// </summary>
public sealed record GradeLine(string LearningArea, IReadOnlyList<TermMark> Terms, bool IsPart = false)
{
    /// <summary>Senior high only.</summary>
    public decimal? Units { get; init; }

    /// <summary>Left out, it is every term of the school year.</summary>
    public IReadOnlyList<int>? TermsTaught { get; init; }

    /// <summary>Set once the learner finished the Summer Remedial Class.</summary>
    public int? RemedialClassMark { get; init; }

    public IReadOnlyList<string>? PrerequisiteOf { get; init; }
}

/// <summary>What the school head decided about a learner whose promotion the rules leave to people.</summary>
public sealed record SchoolHeadDecision(PromotionOutcome Outcome, string Reason, DateOnly DecidedOn);

/// <summary>
/// What a card is made from. Final grades, the general average and the promotion are not here, because a card
/// that was given them could contradict its own term grades.
/// </summary>
/// <param name="ThroughTerm">The card is issued after each term, so this is 1, 2 or 3.</param>
/// <param name="AbsenceDecision">Only for a learner over the limit of absences.</param>
/// <param name="Decision">Only for a learner whose promotion waits for the school head.</param>
public sealed record NumericalCardInput(
    School School,
    Learner Learner,
    Section Section,
    int ThroughTerm,
    IReadOnlyList<GradeLine> Lines,
    IReadOnlyList<TermAttendance> Attendance,
    string? SchoolHeadName = null,
    string? Comment = null,
    AbsenceDecision? AbsenceDecision = null,
    SchoolHeadDecision? Decision = null);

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

/// <summary>A card that is ready to draw. It holds what is printed, with the reason for every blank in <c>Notes</c>.</summary>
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

    /// <summary>For the school before it issues the card, never printed: what another answer to an open question changes.</summary>
    public IReadOnlyList<string> StaffNotes { get; init; } = [];

    /// <summary>The results behind the printed general average and remark. Null until the year ends or while they are held.</summary>
    public GeneralAverageResult? AverageResult { get; init; }

    public PromotionResult? PromotionResult { get; init; }
}
