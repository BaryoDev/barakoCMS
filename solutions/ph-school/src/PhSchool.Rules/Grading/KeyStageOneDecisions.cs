namespace PhSchool.Rules.Grading;

/// <summary>What the school decided for a learner who is graded with descriptors. Nothing here is worked out.</summary>
/// <param name="Retain">True only as the school's recommendation after the parents were consulted.</param>
/// <param name="Reason">In the school's words.</param>
/// <param name="Interventions">What was done to help before this was decided.</param>
/// <param name="ParentsConsultedOn">The day of the meeting.</param>
public sealed record KeyStageOneDecision(
    bool Retain, string? Reason = null, string? Interventions = null, DateOnly? ParentsConsultedOn = null);

/// <summary>Ratings of one learning area or developmental domain. The year-end rating is the adviser's own choice.</summary>
public sealed record DescriptiveRecord(
    string Area, IReadOnlyList<string?> TermCodes, string? YearEndCode = null, string? Narrative = null);

public static class KeyStageOne
{
    /// <summary>What is missing from a decision before it can be recorded, or an empty list.</summary>
    /// <param name="policy">The rules of the grade level.</param>
    /// <param name="decision">What the school wants to record.</param>
    /// <param name="absence">The check of the learner's absences. Left out, absences are not looked at.</param>
    public static IReadOnlyList<string> Problems(GradingPolicy policy, KeyStageOneDecision decision, AbsenceResult? absence = null)
    {
        if (policy.Descriptive is null)
        {
            return [$"{policy.GradeLevel} in school year {policy.SchoolYear} is graded with numbers."];
        }

        List<string> problems = absence is { SchoolHeadMustDecide: true }
            ? ["The learner is over the limit of absences, and the school head has not decided what that means."]
            : [];
        if (!decision.Retain)
        {
            if (absence is { NoCredit: true })
            {
                problems.Add("The school head decided on no credit because of absences, but this decision promotes the learner. Check both.");
            }

            return problems;
        }

        if (string.IsNullOrWhiteSpace(decision.Reason))
        {
            problems.Add("A retention needs a reason: serious difficulty in foundational skills. Age, one result or academic performance alone is not a reason.");
        }

        if (string.IsNullOrWhiteSpace(decision.Interventions))
        {
            problems.Add("A retention needs the interventions that were tried before it.");
        }

        if (decision.ParentsConsultedOn is null)
        {
            problems.Add("A retention needs the date the parents were consulted.");
        }

        return problems;
    }

    /// <summary>Mistakes in recorded ratings. An empty rating is fine, because a term may not be over.</summary>
    public static IReadOnlyList<string> Problems(GradingPolicy policy, DescriptiveRecord record)
    {
        if (policy.Descriptive is not DescriptiveGrading rules)
        {
            return [$"{policy.GradeLevel} in school year {policy.SchoolYear} is graded with numbers."];
        }

        List<string> problems = [];
        if (record.TermCodes.Count > policy.Terms.Value)
        {
            problems.Add($"{record.Area} has more ratings than there are terms.");
        }

        if (record.TermCodes.Append(record.YearEndCode).Any(code => code is not null && rules.Find(code) is null))
        {
            problems.Add($"{record.Area} has a rating that is not one of {string.Join(", ", rules.Ratings.Value.Select(rating => rating.Code))}.");
        }

        return problems;
    }

    /// <summary>
    /// The range of numbers a rating stands for, for a paper that formally requires one. It is never a single
    /// grade and never replaces the rating on a report to parents.
    /// </summary>
    public static Answer<NumericEquivalent> EquivalentOf(GradingPolicy policy, string code)
    {
        if (policy.Descriptive is not DescriptiveGrading rules || rules.Find(code) is not DescriptiveRating rating)
        {
            return Answer<NumericEquivalent>.Refused($"'{code}' is not a rating of {policy.GradeLevel} in school year {policy.SchoolYear}.");
        }

        return rating.Equivalent is GradeRange range
            ? Answer<NumericEquivalent>.Given(new NumericEquivalent(
                range, "The original basis of this rating was descriptive. The numbers are a range, given only because they were formally required."))
            : Answer<NumericEquivalent>.Refused($"{rating.English} has no range of numbers.");
    }
}

public sealed record NumericEquivalent(GradeRange Range, string MustSay);
