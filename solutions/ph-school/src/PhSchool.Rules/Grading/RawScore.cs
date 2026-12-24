namespace PhSchool.Rules.Grading;

public enum ScoreStatus
{
    Recorded,
    Blank,
    Excused,
}

/// <summary>One score as the teacher wrote it. A blank is not a zero.</summary>
public sealed record RawScore
{
    private RawScore(ScoreStatus status, decimal? score, decimal? highest, string? excuse, string? approvedBy)
    {
        Status = status;
        Score = score;
        Highest = highest;
        Excuse = excuse;
        ApprovedBy = approvedBy;
    }

    public ScoreStatus Status { get; }

    public decimal? Score { get; }

    public decimal? Highest { get; }

    public string? Excuse { get; }

    public string? ApprovedBy { get; }

    public static RawScore Recorded(decimal score, decimal highest) => new(ScoreStatus.Recorded, score, highest, null, null);

    public static RawScore Blank(decimal? highest = null) => new(ScoreStatus.Blank, null, highest, null, null);

    public static RawScore Excused(decimal? highest = null, string? reason = null, string? approvedBy = null) =>
        new(ScoreStatus.Excused, null, highest, reason, approvedBy);
}

/// <summary>Everything recorded for one learner in one learning area in one term. A null exam has not been given.</summary>
public sealed record TermScores(
    IReadOnlyList<RawScore> WrittenWorks,
    IReadOnlyList<RawScore> PerformanceTasks,
    RawScore? FirstSummative = null,
    RawScore? SecondSummative = null,
    RawScore? TermExam = null);

/// <summary>Percentages worked out somewhere else. Give the three examinations, or the one examinations percentage.</summary>
public sealed record TermPercentages(
    decimal? WrittenWorks,
    decimal? PerformanceTasks,
    decimal? Examinations = null,
    decimal? FirstSummative = null,
    decimal? SecondSummative = null,
    decimal? TermExam = null);
