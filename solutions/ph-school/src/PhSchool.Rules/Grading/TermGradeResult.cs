namespace PhSchool.Rules.Grading;

/// <summary>One of the three examinations, as it entered the examinations percentage.</summary>
public sealed record ExamPartStep(
    string Name, int Percent, decimal? RawTotal, decimal? HighestTotal, ExactNumber? Percentage);

/// <summary>One line of the working. A percentage is null while the component is held.</summary>
public sealed record ComponentStep(
    GradeComponent Component,
    int Weight,
    decimal? RawTotal,
    decimal? HighestTotal,
    ExactNumber? Percentage,
    ExactNumber? WeightedScore,
    IReadOnlyList<ExamPartStep> ExamParts);

/// <summary>
/// A term grade with everything a teacher needs to see how it was reached. When it is held or refused the
/// grade is null, never 0, and <c>Reasons</c> says why.
/// </summary>
public sealed record TermGradeResult(AnswerState State, IReadOnlyList<string> Reasons)
{
    public LearningAreaGroup? Group { get; init; }

    public IReadOnlyList<ComponentStep> Components { get; init; } = [];

    public ExactNumber? InitialGrade { get; init; }

    /// <summary>The whole grade before the lowest grade of a report card was applied.</summary>
    public int? GradeBeforeFloor { get; init; }

    public int? TermGrade { get; init; }

    public bool FloorUsed => TermGrade is int grade && grade != GradeBeforeFloor;

    public bool Transmuted { get; init; }

    public DescriptorBand? Descriptor { get; init; }

    /// <summary>Other whole grades the same scores give when an open question is answered another way.</summary>
    public IReadOnlyList<OtherReading> OtherReadings { get; init; } = [];

    public IReadOnlyList<AssumptionInForce> Assumptions { get; init; } = [];

    /// <summary>Things worth a look that stop nothing.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public Doubts Doubts => new(OtherReadings, Assumptions);

    internal static TermGradeResult Refused(params IReadOnlyList<string> reasons) => new(AnswerState.Refused, reasons);
}
