#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

/// <summary>The whole grade of one term. It is null, with a reason, while the grade is held.</summary>
/// <param name="BeforeFloor">The grade that was worked out, when the lowest grade of a report card replaced it.</param>
public sealed record TermMark(int Term, int? Grade, string? HeldBecause = null, int? BeforeFloor = null)
{
    public bool FloorUsed => Grade is int grade && BeforeFloor is int before && before != grade;

    public static TermMark From(int term, TermGradeResult result) => new(
        term,
        result.TermGrade,
        result.TermGrade is null ? string.Join(" ", result.Reasons) : null,
        result.GradeBeforeFloor);

    /// <summary>A mark from a term grade somebody else worked out: rounded and floored as the policy says.</summary>
    public static TermMark From(int term, decimal grade, NumericalGrading rules)
    {
        int rounded = ExactNumber.From(grade).RoundToWhole(rules.HalfRounding.Value);
        return new TermMark(term, rules.Floored(FloorPlace.TermGrade, rounded), BeforeFloor: rounded);
    }
}

/// <param name="Mean">The exact average before rounding.</param>
/// <param name="BeforeFloor">The rounded grade before the lowest grade of a report card was applied.</param>
/// <param name="Passed">The rounded grade is at the passing mark or above.</param>
/// <param name="TermsAveraged">Empty when only a sum over some of the terms was given.</param>
/// <param name="OtherReadings">Other whole grades an open question could give.</param>
public sealed record FinalGradeResult(
    int Grade,
    ExactNumber Mean,
    int BeforeFloor,
    bool Passed,
    DescriptorBand Descriptor,
    IReadOnlyList<int> TermsAveraged,
    IReadOnlyList<OtherReading> OtherReadings,
    IReadOnlyList<AssumptionInForce> Assumptions);

public static class FinalGrading
{
    private const string RatingsAreNotAveraged = " Ratings are never averaged. The adviser chooses any year-end rating.";

    /// <summary>The average of the rounded term grades, rounded once more.</summary>
    /// <param name="policy">The rules of the grade level.</param>
    /// <param name="marks">One mark for each term the learning area was taught.</param>
    /// <param name="termsTaught">Left out, it is every term of the school year.</param>
    public static Answer<FinalGradeResult> Compute(
        GradingPolicy policy, IReadOnlyList<TermMark> marks, IReadOnlyList<int>? termsTaught = null)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<FinalGradeResult>.Refused(TermGrading.NotNumerical(policy) + RatingsAreNotAveraged);
        }

        IReadOnlyList<int> terms = termsTaught ?? [.. Enumerable.Range(1, policy.Terms.Value)];
        if (Problem(policy, marks, terms) is string problem)
        {
            return Answer<FinalGradeResult>.Refused(problem);
        }

        List<string> held = [];
        List<TermMark> used = [];
        foreach (int term in terms)
        {
            TermMark? mark = marks.FirstOrDefault(mark => mark.Term == term);
            if (mark?.Grade is null)
            {
                held.Add($"Term {term} has no grade yet. {mark?.HeldBecause}".TrimEnd());
                continue;
            }

            used.Add(mark);
        }

        return held.Count > 0
            ? Answer<FinalGradeResult>.Held(held)
            : Answer<FinalGradeResult>.Given(Average(policy, rules, used));
    }

    /// <summary>The same from the sum of the printed term grades and the number of terms taught.</summary>
    public static Answer<FinalGradeResult> FromSum(GradingPolicy policy, int sum, int count)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<FinalGradeResult>.Refused(TermGrading.NotNumerical(policy) + RatingsAreNotAveraged);
        }

        int terms = policy.Terms.Value;
        if (count < 1 || count > terms)
        {
            return Answer<FinalGradeResult>.Refused($"The number of term grades is 1 to {terms}.");
        }

        if (sum < 0 || sum > 100 * count)
        {
            return Answer<FinalGradeResult>.Refused($"The sum of {count} term grades is 0 to {100 * count}.");
        }

        ExactNumber mean = (ExactNumber)sum / count;
        int lowest = rules.MinimumGrade.Value;
        if (mean < lowest && rules.FloorPlace.Value == FloorPlace.TermGrade)
        {
            return Answer<FinalGradeResult>.Refused(
                $"A sum of {sum} has a term grade below {lowest}, the lowest that is given. Give the term grades one by one.");
        }

        bool floorMatters = mean < lowest;
        return Answer<FinalGradeResult>.Given(Result(
            rules,
            mean,
            count == terms ? [.. Enumerable.Range(1, terms)] : [],
            HalfReadings(rules, mean),
            [
                count < terms ? rules.PartYearUsesTermsTaught : null,
                floorMatters ? rules.MinimumGrade : null,
                floorMatters ? rules.FloorPlace : null,
            ]));
    }

    internal static ExactNumber Mean(IEnumerable<ExactNumber> values)
    {
        List<ExactNumber> all = [.. values];
        return ExactNumber.Sum(all) / all.Count;
    }

    /// <summary>The result for a mean that is already worked out, which a composite area needs too.</summary>
    internal static FinalGradeResult Result(
        NumericalGrading rules,
        ExactNumber mean,
        IReadOnlyList<int> terms,
        IEnumerable<OtherReading> others,
        IEnumerable<Setting?> settings)
    {
        int beforeFloor = mean.RoundToWhole(rules.HalfRounding.Value);
        int grade = rules.Floored(FloorPlace.FinalGrade, beforeFloor);
        List<OtherReading> readings = [];
        foreach (OtherReading other in others.Where(other => other.Grade != grade))
        {
            if (!readings.Exists(reading => reading.Grade == other.Grade && reading.Key == other.Key))
            {
                readings.Add(other);
            }
        }

        return new FinalGradeResult(
            grade,
            mean,
            beforeFloor,
            grade >= rules.PassMark.Value,
            rules.DescriptorOf(grade),
            terms,
            readings,
            AssumptionInForce.From([.. settings, rules.HalfRounding, rules.PassMark]));
    }

    private static FinalGradeResult Average(GradingPolicy policy, NumericalGrading rules, List<TermMark> used)
    {
        ExactNumber mean = Mean(used.Select(mark => (ExactNumber)mark.Grade!.Value));
        List<OtherReading> others = HalfReadings(rules, mean);
        bool floorMatters = used.Exists(mark => mark.FloorUsed) || mean.RoundToWhole(HalfRounding.Down) < rules.MinimumGrade.Value;
        if (used.Exists(mark => mark.FloorUsed))
        {
            int unfloored = Mean(used.Select(mark => (ExactNumber)(mark.BeforeFloor ?? mark.Grade!.Value)))
                .RoundToWhole(rules.HalfRounding.Value);
            others.Add(new(
                rules.FloorPlace.Key,
                "the average is taken before the lowest grade is applied",
                Math.Max(unfloored, rules.MinimumGrade.Value)));
            others.Add(new(rules.MinimumGrade.Key, "no lowest grade at all", unfloored));
        }

        return Result(
            rules,
            mean,
            [.. used.Select(mark => mark.Term)],
            others,
            [
                used.Count < policy.Terms.Value ? rules.PartYearUsesTermsTaught : null,
                floorMatters ? rules.MinimumGrade : null,
                floorMatters ? rules.FloorPlace : null,
            ]);
    }

    private static List<OtherReading> HalfReadings(NumericalGrading rules, ExactNumber mean) =>
    [
        new(rules.HalfRounding.Key, "an exact half goes down", rules.Floored(FloorPlace.FinalGrade, mean.RoundToWhole(HalfRounding.Down))),
        new(rules.HalfRounding.Key, "an exact half goes up", rules.Floored(FloorPlace.FinalGrade, mean.RoundToWhole(HalfRounding.Up))),
    ];

    private static string? Problem(GradingPolicy policy, IReadOnlyList<TermMark> marks, IReadOnlyList<int> terms)
    {
        int last = policy.Terms.Value;
        if (terms.Count == 0 || terms.Any(term => term < 1 || term > last) || terms.Distinct().Count() != terms.Count)
        {
            return $"The terms taught are one or more of 1 to {last}, each once.";
        }

        if (marks.GroupBy(mark => mark.Term).Any(term => term.Count() > 1))
        {
            return "A term has two grades.";
        }

        if (marks.FirstOrDefault(mark => mark.Grade is not null && !terms.Contains(mark.Term)) is TermMark extra)
        {
            return $"Term {extra.Term} has a grade, but the learning area was not taught in that term.";
        }

        return marks.Any(mark => mark.Grade is < 0 or > 100) ? "A term grade is 0 to 100." : null;
    }
}
