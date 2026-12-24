using PhSchool.Module.Grading;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Features;

/// <summary>One learner's grade in one learning area and term. <c>Grade</c> is null exactly when <c>Reasons</c> says why.</summary>
/// <remarks>
/// <para><c>State</c>: Given, Held while something is missing, or Refused when it cannot be worked out from what was entered.</para>
/// <para><c>Steps</c>: How the grade was worked out. Left out when it came from another school.</para>
/// <para><c>Open</c>: What another answer to a question nobody has settled would give.</para>
/// </remarks>
internal sealed record GradeAnswer(
    int Term, string State, int? Grade, IReadOnlyList<string> Reasons, string? Descriptor, bool LowestGradeUsed, string? FromSchool,
    GradeSteps? Steps, IReadOnlyList<OpenAnswer> Open, IReadOnlyList<OpenQuestion> Assumptions, IReadOnlyList<string> Warnings, RatingAnswer? Rating)
{
    public static GradeAnswer From(SheetTerm term, TermOutcome outcome)
    {
        var result = outcome.Result;
        return new GradeAnswer(
            term.Number, outcome.State.ToString(), outcome.Mark.Grade, outcome.Reasons, result?.Descriptor?.English, outcome.Mark.FloorUsed,
            outcome.Mark.Outside?.School, result is null ? null : GradeSteps.From(result), OpenAnswer.From(result?.OtherReadings ?? []),
            OpenQuestion.From(result?.Assumptions ?? []), result?.Warnings ?? [],
            outcome.Rating is { } rating ? new RatingAnswer(rating.Code, rating.Narrative) : null);
    }
}

internal sealed record RatingAnswer(string Code, string? Narrative);

internal sealed record OpenQuestion(string Key, string Question)
{
    public static IReadOnlyList<OpenQuestion> From(IEnumerable<AssumptionInForce> assumptions) => [.. assumptions.Select(a => new OpenQuestion(a.Key, a.Question))];
}

internal sealed record OpenAnswer(string Key, string IfTheAnswerIs, int Grade, bool? Passed)
{
    public static IReadOnlyList<OpenAnswer> From(IEnumerable<OtherReading> readings) => [.. readings.Select(r => new OpenAnswer(r.Key, r.Choice, r.Grade, r.Passed))];
}

/// <summary>The steps from scores to grade, percentages with four decimals. The rules keep them exact.</summary>
internal sealed record GradeSteps(IReadOnlyList<ComponentAnswer> Components, decimal? InitialGrade, int? BeforeLowestGrade, bool Transmuted)
{
    private const int Decimals = 4;

    public static GradeSteps From(TermGradeResult result) => new(
        [
            .. result.Components.Select(c => new ComponentAnswer(
                c.Component.ToString(), c.Weight, c.RawTotal, c.HighestTotal, c.Percentage?.ToDecimal(Decimals), c.WeightedScore?.ToDecimal(Decimals),
                [.. c.ExamParts.Select(p => new ExamPartAnswer(p.Name, p.Percent, p.RawTotal, p.HighestTotal, p.Percentage?.ToDecimal(Decimals)))])),
        ],
        result.InitialGrade?.ToDecimal(Decimals), result.GradeBeforeFloor, result.Transmuted);
}

internal sealed record ComponentAnswer(
    string Component, int Weight, decimal? RawTotal, decimal? HighestTotal, decimal? Percentage, decimal? WeightedScore, IReadOnlyList<ExamPartAnswer> Parts);

internal sealed record ExamPartAnswer(string Name, int Percent, decimal? RawTotal, decimal? HighestTotal, decimal? Percentage);

/// <summary>Whether the grades of a class can change in a term, and who last locked or reopened it.</summary>
internal sealed record TermLockAnswer(Guid TermId, int Term, bool Locked, Guid? By, string? At, string? Reason)
{
    public static TermLockAnswer From(SheetTerm term, TermState state) => new(term.Id, term.Number, state.Locked, state.By, state.At, state.Reason);
}
