#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

/// <summary>The final grade after the Summer Remedial Class: the average of the final grade and the remedial class mark.</summary>
/// <param name="RecomputedFinalGrade">Null when the school tests the exact average and rounds nothing.</param>
/// <param name="PassDependsOnRounding">An open rounding question decides whether the learner passes.</param>
/// <param name="PassDependsOnFloor">The lowest grade of a report card decides whether the learner passes.</param>
public sealed record RemedialResult(
    int FinalGrade,
    int RemedialClassMark,
    ExactNumber Mean,
    int? RecomputedFinalGrade,
    bool Passed,
    bool PassDependsOnRounding,
    bool PassDependsOnFloor,
    IReadOnlyList<OtherReading> OtherReadings,
    IReadOnlyList<AssumptionInForce> Assumptions);

public static class Remedials
{
    internal const string NotRounded = "the average is tested as it is";
    internal const string IsRounded = "the average is rounded first";

    /// <summary>
    /// A remedial class mark of 75 is not enough by itself. The average with the failed final grade must
    /// reach the passing mark.
    /// </summary>
    /// <param name="doubts">What is open about the final grade. Left out, it is judged by the grade alone.</param>
    public static Answer<RemedialResult> Compute(GradingPolicy policy, int finalGrade, int remedialClassMark, Doubts? doubts = null)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<RemedialResult>.Refused(TermGrading.NotNumerical(policy) + " There is no remedial class mark.");
        }

        if (finalGrade is < 0 or > 100 || remedialClassMark is < 0 or > 100)
        {
            return Answer<RemedialResult>.Refused("A final grade and a remedial class mark are 0 to 100.");
        }

        int pass = rules.PassMark.Value;
        if (finalGrade >= pass)
        {
            string open = doubts?.OtherReadings.FirstOrDefault(reading => reading.Grade < pass) is OtherReading other
                ? $" Another answer to an open question gives {other.Grade}, which fails: {other.Choice}."
                : "";
            return Answer<RemedialResult>.Refused($"A final grade of {finalGrade} already passes, so there is nothing to recompute.{open}");
        }

        return Answer<RemedialResult>.Given(Recompute(rules, finalGrade, remedialClassMark, doubts ?? Doubts.OfPrinted(rules, finalGrade)));
    }

    private static RemedialResult Recompute(NumericalGrading rules, int finalGrade, int remedialClassMark, Doubts open)
    {
        ExactNumber mean = FinalGrading.Mean([finalGrade, remedialClassMark]);
        int recomputed = mean.RoundToWhole(rules.HalfRounding.Value);
        bool rounded = rules.Promotion.RemedialGradeIsRounded.Value;
        bool passed = Passes(rules, mean);
        List<OtherReading> readings =
        [
            .. Doubts.AnswersIn(rules, [open]).Concat(RoundingAnswers(rules)).Select(answer =>
                Reading(rules, answer, open.Under(answer, finalGrade), remedialClassMark)),
        ];
        return new RemedialResult(
            finalGrade,
            remedialClassMark,
            mean,
            rounded ? recomputed : null,
            passed,
            readings.Exists(reading => reading.Passed != passed && rules.IsAboutRounding(reading.Key)),
            readings.Exists(reading => reading.Passed != passed && rules.IsAboutTheFloor(reading.Key)),
            [.. readings.Where(reading => reading.Grade != recomputed || reading.Passed != passed)
                .DistinctBy(reading => (reading.Key, reading.Grade, reading.Passed))],
            Doubts.Merge(
                AssumptionInForce.From(
                    [rules.Promotion.RemedialGradeIsRounded, rules.HalfRounding, rules.Promotion.RemedialGradeEntersGeneralAverage]),
                open.Assumptions));
    }

    /// <summary>The average could be tested as it is, or be rounded first with an exact half going any way.</summary>
    internal static IReadOnlyList<OpenAnswer> RoundingAnswers(NumericalGrading rules)
    {
        string key = rules.Promotion.RemedialGradeIsRounded.Key;
        return rules.Promotion.RemedialGradeIsRounded.Value
            ? [new(key, NotRounded)]
            : [.. Doubts.HalfAnswers(rules).Select(half => new OpenAnswer(key, $"{IsRounded}, {half.Choice}"))];
    }

    /// <summary>Whether an average with a remedial class mark passes, as the school chose or under another answer.</summary>
    internal static bool Passes(NumericalGrading rules, ExactNumber mean, OpenAnswer? under = null)
    {
        bool rounded = under?.Key == rules.Promotion.RemedialGradeIsRounded.Key
            ? under.Value.Choice != NotRounded
            : rules.Promotion.RemedialGradeIsRounded.Value;
        return rounded
            ? mean.RoundToWhole(under?.HalfIn(rules) ?? rules.HalfRounding.Value) >= rules.PassMark.Value
            : mean >= rules.PassMark.Value;
    }

    /// <summary>With another answer. A final grade that then passes by itself needs no remedial class.</summary>
    private static OtherReading Reading(NumericalGrading rules, OpenAnswer answer, int finalGrade, int mark)
    {
        ExactNumber mean = FinalGrading.Mean([finalGrade, mark]);
        return finalGrade >= rules.PassMark.Value
            ? new(answer.Key, answer.Choice, finalGrade, true)
            : new(answer.Key, answer.Choice, mean.RoundToWhole(answer.HalfIn(rules)), Passes(rules, mean, answer));
    }
}
