namespace PhSchool.Rules.Grading;

/// <summary>
/// Scores of one component added together: total raw over total highest possible. It is not an average of
/// percentages, so a long quiz weighs more than a short one.
/// </summary>
public sealed record ScorePool(
    decimal RawTotal,
    decimal HighestTotal,
    ExactNumber? Percentage,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> HeldBecause,
    IReadOnlyList<string> Warnings,
    bool HasExcused,
    bool HasZero)
{
    public static ScorePool Of(string name, IReadOnlyList<RawScore> scores, MissingScoreRules rules)
    {
        List<string> problems = [];
        List<string> held = [];
        List<string> warnings = [];
        decimal raw = 0;
        decimal highest = 0;
        for (int i = 0; i < scores.Count; i++)
        {
            RawScore score = scores[i];
            string which = scores.Count == 1 ? name : $"{name}, score {i + 1}";
            if (Problem(score) is string problem)
            {
                problems.Add($"{which}: {problem}");
                continue;
            }

            switch (Treatment(score, rules))
            {
                case ScoreTreatment.HoldTheTerm:
                    held.Add($"{which} is {(score.Status == ScoreStatus.Blank ? "not recorded yet" : "excused, and somebody must settle how it counts")}.");
                    break;
                case ScoreTreatment.LeaveOut:
                    WarnAboutExcuse(which, score, warnings);
                    break;
                default:
                    raw += score.Score!.Value;
                    highest += score.Highest!.Value;
                    break;
            }
        }

        if (problems.Count == 0 && held.Count == 0 && highest == 0)
        {
            held.Add($"{name} has no score that counts. The school head decides what to do with its weight.");
        }

        bool complete = problems.Count == 0 && held.Count == 0;
        return new ScorePool(
            raw,
            highest,
            complete ? ExactNumber.From(raw) * 100 / ExactNumber.From(highest) : null,
            problems,
            held,
            warnings,
            scores.Any(score => score.Status == ScoreStatus.Excused),
            scores.Any(score => score.Score == 0));
    }

    /// <summary>The percentage as the school's steps take it. The exact one is <c>Percentage</c>.</summary>
    public ExactNumber? PercentageFor(NumericalGrading rules) =>
        Percentage is ExactNumber exact ? new Rounding(rules.IntermediateRounding.Value, rules.HalfRounding.Value).Step(exact) : null;

    public IReadOnlyList<AssumptionInForce> AssumptionsFor(NumericalGrading rules) => AssumptionInForce.From(
    [
        HasExcused ? rules.MissingScores.Excused : null,
        HasZero ? rules.MissingScores.Zero : null,
        rules.IntermediateRounding,
    ]);

    private static ScoreTreatment Treatment(RawScore score, MissingScoreRules rules) => score.Status switch
    {
        ScoreStatus.Blank => rules.Blank.Value,
        ScoreStatus.Excused => rules.Excused.Value,
        _ => ScoreTreatment.CountAsEntered,
    };

    private static string? Problem(RawScore score)
    {
        if (score.Highest is <= 0)
        {
            return "the highest possible score must be more than 0.";
        }

        if (score.Status != ScoreStatus.Recorded)
        {
            return null;
        }

        return score.Score switch
        {
            < 0 => "a score cannot be below 0.",
            decimal value when value > score.Highest => "the score is above the highest possible score.",
            _ => null,
        };
    }

    private static void WarnAboutExcuse(string which, RawScore score, List<string> warnings)
    {
        if (score.Status == ScoreStatus.Excused
            && (string.IsNullOrWhiteSpace(score.Excuse) || string.IsNullOrWhiteSpace(score.ApprovedBy)))
        {
            warnings.Add($"{which} is excused without a reason or without the name of who approved it.");
        }
    }
}
