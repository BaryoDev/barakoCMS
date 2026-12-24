#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

/// <param name="Name">Used to list awardees in order.</param>
/// <param name="GeneralAverage">A whole number by definition. Anything else is rounded first.</param>
/// <param name="FinalGrades">One for each learning area.</param>
/// <param name="HasDerogatoryRecord">The school says yes or no. Null means nobody has said.</param>
public sealed record AwardCandidate(
    string Name, decimal GeneralAverage, IReadOnlyList<int> FinalGrades, bool? HasDerogatoryRecord)
{
    /// <summary>What is open about each final grade, in the same order. Empty when that is not known.</summary>
    public IReadOnlyList<Doubts> FinalDoubts { get; init; } = [];

    public Doubts AverageDoubts { get; init; } = Doubts.None;

    /// <summary>A candidate from grades that were worked out here, so nothing that is open about them is lost.</summary>
    public static AwardCandidate From(
        string name, GeneralAverageResult average, IReadOnlyList<FinalGradeResult> finals, bool? hasDerogatoryRecord) =>
        new(name, average.Average, [.. finals.Select(final => final.Grade)], hasDerogatoryRecord)
        {
            FinalDoubts = [.. finals.Select(final => final.Doubts)],
            AverageDoubts = average.Doubts,
        };
}

/// <param name="Qualifies">Every condition is met.</param>
/// <param name="SchoolChooses">The grade level gets this award only when the school gives it there.</param>
/// <param name="Reasons">The conditions that are not met.</param>
/// <param name="DependsOnRounding">Whether the general average reaches the line depends on how it is rounded.</param>
public sealed record AwardResult(bool Qualifies, bool SchoolChooses, IReadOnlyList<string> Reasons, bool DependsOnRounding)
{
    /// <summary>Another answer to an open question changes whether the learner qualifies.</summary>
    public bool CouldDiffer { get; init; }

    /// <summary>Things worth a look that stop nothing.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public IReadOnlyList<AssumptionInForce> Assumptions { get; init; } = [];
}

public sealed record NotDecided(string Name, string Reason);

/// <summary>Those who qualify, in alphabetical order without a rank, and those nobody can decide on yet.</summary>
/// <param name="CouldDiffer">Awardees and others whose result another answer to an open question would change.</param>
public sealed record AwardList(IReadOnlyList<string> Awardees, IReadOnlyList<NotDecided> NotDecided, IReadOnlyList<string> CouldDiffer);

/// <param name="FinalGrade">Null while it is held.</param>
public sealed record AreaGrade(string LearnerName, int? FinalGrade);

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

        if (candidate.HasDerogatoryRecord is not bool record)
        {
            return Answer<AwardResult>.Held("The school has not said whether the learner has a derogatory record this year.");
        }

        AcademicExcellenceRule rule = policy.Awards.AcademicExcellence.Value;
        ExactNumber exact = ExactNumber.From(candidate.GeneralAverage);
        int average = exact.RoundToWhole(rules.HalfRounding.Value);
        IReadOnlyList<string> reasons = Reasons(rule, average, candidate.FinalGrades, record);
        bool reaches = average >= rule.LowestGeneralAverage;
        bool dependsOnRounding = reaches != exact >= rule.LowestGeneralAverage
            || Doubts.HalfReadings(rules, exact).Any(half => reaches != half.Grade >= rule.LowestGeneralAverage);
        return Answer<AwardResult>.Given(new AwardResult(
            reasons.Count == 0,
            policy.Awards.Availability.Value == AcademicAwards.SchoolChoice,
            reasons,
            dependsOnRounding)
        {
            CouldDiffer = (dependsOnRounding && !record && candidate.FinalGrades.All(grade => grade >= rule.LowestFinalGrade))
                || Alternatives(rules, rule, candidate, average, record).Any(qualifies => qualifies != (reasons.Count == 0)),
            Warnings = AverageWarnings(rules, average, candidate.FinalGrades),
            Assumptions = Doubts.Merge(
            [
                AssumptionInForce.From([policy.Awards.AcademicExcellence, rules.HalfRounding]),
                candidate.AverageDoubts.Assumptions,
                .. candidate.FinalDoubts.Select(open => open.Assumptions),
            ]),
        });
    }

    /// <summary>Those who qualify, in alphabetical order. Nobody is left out without a reason.</summary>
    public static AwardList AcademicExcellenceList(GradingPolicy policy, IEnumerable<AwardCandidate> candidates)
    {
        List<(string Name, Answer<AwardResult> Answer)> all =
            [.. candidates.Select(candidate => (candidate.Name, AcademicExcellence(policy, candidate)))
                .OrderBy(candidate => candidate.Name, FilipinoNameOrder.Instance)];
        return new AwardList(
            [.. all.Where(one => one.Answer is { IsGiven: true, Value.Qualifies: true }).Select(one => one.Name)],
            [.. all.Where(one => !one.Answer.IsGiven).Select(one => new NotDecided(one.Name, string.Join(" ", one.Answer.Reasons)))],
            [.. all.Where(one => one.Answer is { IsGiven: true, Value.CouldDiffer: true }).Select(one => one.Name)]);
    }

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

        if (batch.Any(learner => learner.FinalGrade is null))
        {
            return Answer<IReadOnlyList<string>>.Held(
                [.. batch.Where(learner => learner.FinalGrade is null)
                    .Select(learner => $"{learner.LearnerName} has no final grade yet, so the highest grade of the batch is not known.")]);
        }

        int highest = batch.Max(learner => learner.FinalGrade) ?? 0;
        return Answer<IReadOnlyList<string>>.Given(highest < policy.Awards.LearningAreaLowestGrade.Value
            ? []
            : [.. batch.Where(learner => learner.FinalGrade == highest)
                .Select(learner => learner.LearnerName)
                .Order(FilipinoNameOrder.Instance)]);
    }

    private static List<string> Reasons(AcademicExcellenceRule rule, int average, IEnumerable<int> finals, bool record)
    {
        List<string> reasons = [];
        if (average < rule.LowestGeneralAverage)
        {
            reasons.Add($"The general average is below {rule.LowestGeneralAverage}.");
        }

        if (finals.Any(grade => grade < rule.LowestFinalGrade))
        {
            reasons.Add($"A final grade is below {rule.LowestFinalGrade}.");
        }

        if (record)
        {
            reasons.Add("There is a derogatory record this school year.");
        }

        return reasons;
    }

    /// <summary>Whether the learner qualifies under each other answer that is open about the grades.</summary>
    private static IEnumerable<bool> Alternatives(
        NumericalGrading rules, AcademicExcellenceRule rule, AwardCandidate candidate, int average, bool record) =>
        Doubts.AnswersIn(rules, candidate.FinalDoubts.Prepend(candidate.AverageDoubts)).Select(answer => Reasons(
            rule,
            candidate.AverageDoubts.Under(answer, average),
            candidate.FinalGrades.Select((grade, i) => i < candidate.FinalDoubts.Count ? candidate.FinalDoubts[i].Under(answer, grade) : grade),
            record).Count == 0);

    /// <summary>In senior high the units are not known here, so nothing can be compared.</summary>
    private static IReadOnlyList<string> AverageWarnings(NumericalGrading rules, int average, IReadOnlyList<int> finals)
    {
        ExactNumber mean = FinalGrading.Mean(finals);
        return rules.GeneralAverage.Value == GeneralAverageMethod.WeightedByUnits
            || average == mean.RoundToWhole(HalfRounding.Up)
            || average == mean.RoundToWhole(HalfRounding.Down)
            ? []
            : [$"The final grades given average {mean.RoundToWhole(rules.HalfRounding.Value)}, not {average}. Check that every learning area is here."];
    }
}
