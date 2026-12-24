using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Features;

/// <summary>One learner's grade in one learning area and term. Without a grade or a rating <c>Reasons</c> says why.</summary>
/// <remarks>
/// <para><c>State</c>: Given, Held while something is missing, or Refused when it cannot be worked out from what was entered.</para>
/// <para><c>Steps</c>: How the grade was worked out. Left out when it came from another school.</para>
/// <para><c>RatingId</c>: The entry of the rating in this class, also of one that was cleared. A new rating is an update of it.</para>
/// <para><c>BroughtFrom</c>: The section the learner was in before, when the grade is from there. It is read only here.</para>
/// <para><c>NeedsDecision</c>: The learner moved within the term, and the school head has to say which scores or ratings count.</para>
/// <para><c>Decision</c>: What the school head said about it.</para>
/// <para><c>ChangedAfterLock</c>: Set when the term is locked and the records of today would give another grade.</para>
/// <para><c>Open</c>: What another answer to a question nobody has settled would give.</para>
/// </remarks>
internal sealed record GradeAnswer(
    int Term, string State, int? Grade, IReadOnlyList<string> Reasons, string? Descriptor, bool LowestGradeUsed, string? FromSchool,
    GradeSteps? Steps, IReadOnlyList<OpenAnswer> Open, IReadOnlyList<OpenQuestion> Assumptions, IReadOnlyList<string> Warnings, RatingAnswer? Rating, Guid? RatingId,
    EarlierClass? BroughtFrom, bool NeedsDecision, MovedDecision? Decision, string? ChangedAfterLock)
{
    public static GradeAnswer From(SheetTerm term, TermOutcome outcome, Guid? ratingId)
    {
        return new GradeAnswer(
            term.Number, outcome.State.ToString(), outcome.Mark.Grade, outcome.Reasons, outcome.Work?.Descriptor, outcome.Mark.FloorUsed,
            outcome.Mark.Outside?.School ?? outcome.Rating?.School, outcome.Work?.Steps, outcome.Work?.Open ?? [], outcome.Work?.Assumptions ?? [], outcome.Work?.Warnings ?? [],
            outcome.Rating is { } rating ? new RatingAnswer(rating.Code, rating.Narrative) : null, ratingId,
            outcome.From, outcome.NeedsDecision,
            outcome.Decision is { } decision ? new MovedDecision(Choices.MovedTermChoices.Single(c => c.Value == decision.Choice).Key, decision.Reason) : null, outcome.ChangedSince);
    }
}

internal sealed record RatingAnswer(string Code, string? Narrative);

/// <summary>A class the learner was in before. <c>LeftOn</c> is null when nobody recorded the day.</summary>
internal sealed record EarlierClass(Guid ClassId, string LearningArea, string Section, DateOnly? LeftOn)
{
    public static EarlierClass From(EarlierRecord record) => new(record.Class.Id, record.Class.Area, record.Section, record.GoneOn);
}

/// <summary>The choice is one of <c>this-section</c>, <c>earlier-section</c>, <c>both-sections</c> and <c>not-counted</c>.</summary>
internal sealed record MovedDecision(string Choice, string Reason);

/// <summary>What an earlier class has of a learner for one term, whether it counts here or not. <c>Grade</c> is what it gives by itself.</summary>
internal sealed record EarlierScores(EarlierClass Class, int Term, bool Locked, int? Grade, RatingAnswer? Rating, IReadOnlyList<EarlierScore> Scores)
{
    public static EarlierScores From(GradeSheet sheet, EarlierRecord record, SheetTerm term)
    {
        var alone = sheet.OfEarlier(record, term);
        return new EarlierScores(
            EarlierClass.From(record), term.Number, sheet.StateOf(record.Class.Id, term.Id).Locked, alone.Mark.Grade,
            alone.Rating is { } rating ? new RatingAnswer(rating.Code, rating.Narrative) : null,
            [.. sheet.ScoresIn(record, term).Select(s => new EarlierScore(s.Item.Title, s.Item.Component, s.Item.GivenOn, s.Item.Highest, s.Score.Score, s.Score.Status == ScoreStatus.Excused))]);
    }
}

internal sealed record EarlierScore(string Title, string Component, DateOnly GivenOn, decimal HighestPossibleScore, decimal? Points, bool Excused);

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
