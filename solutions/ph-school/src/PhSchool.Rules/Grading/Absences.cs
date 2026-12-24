#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

/// <summary>Only a flag. Nothing here ever writes a failing grade.</summary>
/// <param name="Percent">Days absent out of the class days of the whole school year.</param>
/// <param name="OverLimit">More than the limit, not equal to it.</param>
/// <param name="SchoolHeadMustDecide">Over the limit, and neither an exemption nor a no-credit decision is recorded.</param>
/// <param name="ContactParents">The learner reached the number of absences for an early warning.</param>
public sealed record AbsenceResult(
    ExactNumber Percent,
    bool OverLimit,
    bool SchoolHeadMustDecide,
    bool ContactParents,
    decimal MostDaysAllowed,
    AbsenceDecision? Decision,
    IReadOnlyList<AssumptionInForce> Assumptions)
{
    /// <summary>The learner is over the limit and the school head decided against an exemption.</summary>
    public bool NoCredit => OverLimit && Decision is { Exempted: false };

    /// <summary>Things worth a look that stop nothing.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>What the school head decided about a learner over the limit.</summary>
/// <param name="Exempted">True for an exemption, false for no credit.</param>
/// <param name="Reason">Why.</param>
/// <param name="Document">What was shown for an exemption.</param>
/// <param name="DecidedOn">The day of the decision.</param>
public sealed record AbsenceDecision(bool Exempted, string Reason, string? Document, DateOnly DecidedOn);

public static class Absences
{
    /// <param name="policy">The rules of the grade level.</param>
    /// <param name="classDays">Class days from the start of the first term to the end of the last.</param>
    /// <param name="daysAbsent">Half days are allowed.</param>
    /// <param name="decision">The school head's decision, once there is one.</param>
    public static Answer<AbsenceResult> Check(
        GradingPolicy policy, decimal classDays, decimal daysAbsent, AbsenceDecision? decision = null)
    {
        if (classDays <= 0)
        {
            return Answer<AbsenceResult>.Refused("The number of class days in the school year must be more than 0.");
        }

        if (daysAbsent < 0 || daysAbsent > classDays)
        {
            return Answer<AbsenceResult>.Refused("The days absent are 0 up to the number of class days.");
        }

        if (decision is not null && string.IsNullOrWhiteSpace(decision.Reason))
        {
            return Answer<AbsenceResult>.Refused("The school head's decision needs a reason.");
        }

        if (decision is { Exempted: true } && string.IsNullOrWhiteSpace(decision.Document))
        {
            return Answer<AbsenceResult>.Refused("An exemption needs the document it was based on.");
        }

        AbsenceRules rules = policy.Absences;
        ExactNumber percent = ExactNumber.From(daysAbsent) * 100 / ExactNumber.From(classDays);
        bool over = percent > rules.LimitPercent.Value;
        return Answer<AbsenceResult>.Given(new AbsenceResult(
            percent,
            over,
            over && decision is null,
            daysAbsent >= rules.WarningAfterAbsences.Value,
            classDays * rules.LimitPercent.Value / 100m,
            decision,
            AssumptionInForce.From([rules.Period, rules.FailsAutomatically, rules.ExcusedAbsencesCount]))
        {
            Warnings = decision is not null && !over
                ? ["The learner is not over the limit, so the school head's decision changes nothing."]
                : [],
        });
    }
}
