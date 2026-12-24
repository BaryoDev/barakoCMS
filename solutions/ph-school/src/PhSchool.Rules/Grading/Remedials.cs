#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

/// <summary>The final grade after the Summer Remedial Class: the average of the final grade and the remedial class mark.</summary>
/// <param name="RecomputedFinalGrade">Null when the school tests the exact average and rounds nothing.</param>
public sealed record RemedialResult(
    int FinalGrade,
    int RemedialClassMark,
    ExactNumber Mean,
    int? RecomputedFinalGrade,
    bool Passed,
    bool PassedInAnotherReading,
    IReadOnlyList<AssumptionInForce> Assumptions)
{
    /// <summary>True when an open rounding question decides whether the learner passes.</summary>
    public bool PassDependsOnRounding => Passed != PassedInAnotherReading;
}

public static class Remedials
{
    /// <summary>
    /// A remedial class mark of 75 is not enough by itself. The average with the failed final grade must
    /// reach the passing mark.
    /// </summary>
    public static Answer<RemedialResult> Compute(GradingPolicy policy, int finalGrade, int remedialClassMark)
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
            return Answer<RemedialResult>.Refused($"A final grade of {finalGrade} already passes, so there is nothing to recompute.");
        }

        ExactNumber mean = FinalGrading.Mean([finalGrade, remedialClassMark]);
        int recomputed = mean.RoundToWhole(rules.HalfRounding.Value);
        bool rounded = rules.Promotion.RemedialGradeIsRounded.Value;
        bool passed = rounded ? recomputed >= pass : mean >= pass;
        bool passesRoundedUp = mean.RoundToWhole(HalfRounding.Up) >= pass;
        bool passesExactly = mean >= pass;
        bool other = passesRoundedUp == passesExactly ? passed : !passed;
        return Answer<RemedialResult>.Given(new RemedialResult(
            finalGrade,
            remedialClassMark,
            mean,
            rounded ? recomputed : null,
            passed,
            other,
            AssumptionInForce.From(
                [rules.Promotion.RemedialGradeIsRounded, rules.HalfRounding, rules.Promotion.RemedialGradeEntersGeneralAverage])));
    }
}
