namespace PhSchool.Rules.Grading;

/// <param name="Name">Used to list awardees in order.</param>
/// <param name="GeneralAverage">A whole number by definition. Anything else is rounded first.</param>
/// <param name="FinalGrades">One for each learning area.</param>
/// <param name="HasDerogatoryRecord">The school says yes or no. Null means nobody has said.</param>
public sealed record AwardCandidate(
    string Name, decimal GeneralAverage, IReadOnlyList<int> FinalGrades, bool? HasDerogatoryRecord);

/// <param name="Qualifies">Every condition is met.</param>
/// <param name="SchoolChooses">The grade level gets this award only when the school gives it there.</param>
/// <param name="Reasons">The conditions that are not met.</param>
/// <param name="DependsOnRounding">The unrounded average is below the line and the rounded one is not.</param>
public sealed record AwardResult(bool Qualifies, bool SchoolChooses, IReadOnlyList<string> Reasons, bool DependsOnRounding);

public sealed record AreaGrade(string LearnerName, int FinalGrade);

public static class Awards
{
    public static Answer<AwardResult> AcademicExcellence(GradingPolicy policy, AwardCandidate candidate)
    {
        if (policy.Awards.Availability.Value == AcademicAwards.NotGiven || policy.Numerical is not NumericalGrading rules)
        {
            return Answer<AwardResult>.Given(new AwardResult(
                false, false, [$"{policy.GradeLevel} in school year {policy.SchoolYear} has no academic award."], false));
        }

        if (candidate.GeneralAverage is < 0 or > 100 || candidate.FinalGrades.Any(grade => grade is < 0 or > 100))
        {
            return Answer<AwardResult>.Refused("A grade is 0 to 100.");
        }

        if (candidate.FinalGrades.Count == 0)
        {
            return Answer<AwardResult>.Refused("The final grade of every learning area is needed.");
        }

        if (candidate.HasDerogatoryRecord is null)
        {
            return Answer<AwardResult>.Held("The school has not said whether the learner has a derogatory record this year.");
        }

        AcademicExcellenceRule rule = policy.Awards.AcademicExcellence.Value;
        int average = ExactNumber.From(candidate.GeneralAverage).RoundToWhole(rules.HalfRounding.Value);
        List<string> reasons = [];
        if (average < rule.LowestGeneralAverage)
        {
            reasons.Add($"The general average is below {rule.LowestGeneralAverage}.");
        }

        if (candidate.FinalGrades.Any(grade => grade < rule.LowestFinalGrade))
        {
            reasons.Add($"A final grade is below {rule.LowestFinalGrade}.");
        }

        if (candidate.HasDerogatoryRecord.Value)
        {
            reasons.Add("There is a derogatory record this school year.");
        }

        return Answer<AwardResult>.Given(new AwardResult(
            reasons.Count == 0,
            policy.Awards.Availability.Value == AcademicAwards.SchoolChoice,
            reasons,
            average >= rule.LowestGeneralAverage && candidate.GeneralAverage < rule.LowestGeneralAverage));
    }

    /// <summary>Those who qualify, in alphabetical order. There is no rank.</summary>
    public static IReadOnlyList<string> AcademicExcellenceList(GradingPolicy policy, IEnumerable<AwardCandidate> candidates) =>
        [.. candidates
            .Where(candidate => AcademicExcellence(policy, candidate) is { IsGiven: true, Value.Qualifies: true })
            .Select(candidate => candidate.Name)
            .Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The highest final grade of the whole batch, if it is high enough. Every tie shares the award.</summary>
    public static Answer<IReadOnlyList<string>> InLearningArea(GradingPolicy policy, IReadOnlyList<AreaGrade> batch)
    {
        if (policy.Awards.Availability.Value == AcademicAwards.NotGiven)
        {
            return Answer<IReadOnlyList<string>>.Given([]);
        }

        if (batch.Any(learner => learner.FinalGrade is < 0 or > 100))
        {
            return Answer<IReadOnlyList<string>>.Refused("A final grade is 0 to 100.");
        }

        int highest = batch.Count == 0 ? 0 : batch.Max(learner => learner.FinalGrade);
        return Answer<IReadOnlyList<string>>.Given(highest < policy.Awards.LearningAreaLowestGrade.Value
            ? []
            : [.. batch.Where(learner => learner.FinalGrade == highest)
                .Select(learner => learner.LearnerName)
                .Order(StringComparer.OrdinalIgnoreCase)]);
    }
}
