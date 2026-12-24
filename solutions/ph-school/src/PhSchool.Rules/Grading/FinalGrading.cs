#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

/// <summary>The whole grade of one term. It is null, with a reason, while the grade is held.</summary>
/// <param name="BeforeFloor">The grade that was worked out, when the lowest grade of a report card replaced it.</param>
public sealed record TermMark(int Term, int? Grade, string? HeldBecause = null, int? BeforeFloor = null)
{
    public bool FloorUsed => Grade is int grade && BeforeFloor is int before && before != grade;

    /// <summary>What is still open about this grade.</summary>
    public Doubts Doubts { get; init; } = Doubts.None;

    /// <summary>Set when the grade came from another school.</summary>
    public OutsideGrade? Outside { get; init; }

    public static TermMark From(int term, TermGradeResult result) => new(
        term,
        result.TermGrade,
        result.TermGrade is null ? string.Join(" ", result.Reasons) : null,
        result.GradeBeforeFloor)
    {
        Doubts = result.Doubts,
    };

    /// <summary>A mark from a term grade somebody else worked out: rounded and floored as the policy says.</summary>
    public static TermMark From(int term, decimal grade, NumericalGrading rules)
    {
        int rounded = ExactNumber.From(grade).RoundToWhole(rules.HalfRounding.Value);
        return new TermMark(term, rules.Floored(FloorPlace.TermGrade, rounded), BeforeFloor: rounded)
        {
            Doubts = Doubts.OfTyped(rules, grade, rounded),
        };
    }

    /// <summary>A mark from another school. A grade that is not whole gives no mark, and the final grade then says why.</summary>
    public static TermMark From(OutsideGrade given) => new(given.Term, given.Problem() is null ? (int)given.Grade : null)
    {
        Outside = given,
    };

    /// <summary>The grade when the lowest grade comes in at another place. A grade from another school never changes.</summary>
    internal int Under(FloorPlace place, NumericalGrading rules)
    {
        if (Outside is not null || place == rules.FloorPlace.Value)
        {
            return Grade!.Value;
        }

        int workedOut = BeforeFloor ?? Grade!.Value;
        return place == FloorPlace.TermGrade ? Math.Max(workedOut, rules.MinimumGrade.Value) : workedOut;
    }
}

/// <param name="Mean">The exact average before rounding.</param>
/// <param name="BeforeFloor">The rounded grade before the lowest grade of a report card was applied to it.</param>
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
    IReadOnlyList<AssumptionInForce> Assumptions)
{
    /// <summary>
    /// The grade when no lowest grade is applied anywhere, not in the terms either. Null when only a sum of
    /// printed grades is known.
    /// </summary>
    public int? WithoutFloor { get; init; }

    public bool? PassedWithoutFloor { get; init; }

    /// <summary>Terms whose grade came from another school.</summary>
    public IReadOnlyList<int> OutsideTerms { get; init; } = [];

    public Doubts Doubts => new(OtherReadings, Assumptions);
}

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
            floorMatters ? [.. HalfReadings(rules, mean), .. FloorReadings(rules, _ => mean)] : HalfReadings(rules, mean),
            AssumptionInForce.From(
            [
                count < terms ? rules.PartYearUsesTermsTaught : null,
                floorMatters ? rules.MinimumGrade : null,
                floorMatters ? rules.FloorPlace : null,
            ])));
    }

    internal static ExactNumber Mean(IEnumerable<ExactNumber> values)
    {
        List<ExactNumber> all = [.. values];
        return ExactNumber.Sum(all) / all.Count;
    }

    internal static ExactNumber Mean(IEnumerable<int> grades) => Mean(grades.Select(grade => (ExactNumber)grade));

    /// <summary>The result for a mean that is already worked out, which a composite area needs too.</summary>
    internal static FinalGradeResult Result(
        NumericalGrading rules,
        ExactNumber mean,
        IReadOnlyList<int> terms,
        IEnumerable<OtherReading> others,
        IEnumerable<AssumptionInForce> assumptions)
    {
        int beforeFloor = mean.RoundToWhole(rules.HalfRounding.Value);
        int grade = rules.Floored(FloorPlace.FinalGrade, beforeFloor);
        int pass = rules.PassMark.Value;
        return new FinalGradeResult(
            grade,
            mean,
            beforeFloor,
            grade >= pass,
            rules.DescriptorOf(grade),
            terms,
            [.. others.Where(other => other.Grade != grade)
                .DistinctBy(other => (other.Key, other.Grade))
                .Select(other => other with { Passed = other.Grade >= pass })],
            Doubts.Merge(assumptions, AssumptionInForce.From([rules.HalfRounding, rules.PassMark])));
    }

    internal static FinalGradeResult WithoutFloor(NumericalGrading rules, FinalGradeResult result, ExactNumber mean)
    {
        int grade = mean.RoundToWhole(rules.HalfRounding.Value);
        return result with { WithoutFloor = grade, PassedWithoutFloor = grade >= rules.PassMark.Value };
    }

    internal static List<OtherReading> HalfReadings(NumericalGrading rules, ExactNumber mean) =>
        [.. Doubts.HalfReadings(rules, mean).Select(half => half with { Grade = rules.Floored(FloorPlace.FinalGrade, half.Grade) })];

    /// <summary>The final grade for each other place the lowest grade could come in.</summary>
    /// <param name="meanUnder">The average when the lowest grade comes in at that place.</param>
    internal static IEnumerable<OtherReading> FloorReadings(NumericalGrading rules, Func<FloorPlace, ExactNumber> meanUnder)
    {
        int Whole(FloorPlace place) => meanUnder(place).RoundToWhole(rules.HalfRounding.Value);

        FloorPlace chosen = rules.FloorPlace.Value;
        if (chosen != FloorPlace.Nowhere)
        {
            yield return new(rules.MinimumGrade.Key, Doubts.NoFloor, Whole(FloorPlace.Nowhere));
        }

        if (chosen != FloorPlace.TermGrade)
        {
            yield return new(rules.FloorPlace.Key, Doubts.FloorOnTerms, Whole(FloorPlace.TermGrade));
        }

        if (chosen != FloorPlace.FinalGrade)
        {
            yield return new(rules.FloorPlace.Key, Doubts.FloorOnFinal, Math.Max(Whole(FloorPlace.FinalGrade), rules.MinimumGrade.Value));
        }
    }

    /// <summary>
    /// What another answer about rounding gives, in the marks themselves and in every average after them. The
    /// floor is left out, because <see cref="FloorReadings"/> looks at it for all terms at once.
    /// </summary>
    /// <param name="meanWith">The average when a half goes this way and the marks have these grades.</param>
    internal static IEnumerable<OtherReading> CarriedReadings(
        NumericalGrading rules, IReadOnlyList<TermMark> marks, Func<HalfRounding, Func<TermMark, int>, ExactNumber> meanWith) =>
        Doubts.AnswersIn(rules, marks.Select(mark => mark.Doubts))
            .Where(answer => !rules.IsAboutTheFloor(answer.Key))
            .Select(answer => new OtherReading(
                answer.Key,
                answer.Choice,
                rules.Floored(
                    FloorPlace.FinalGrade,
                    meanWith(answer.HalfIn(rules), mark => GradeUnder(rules, answer, mark)).RoundToWhole(answer.HalfIn(rules)))));

    private static int GradeUnder(NumericalGrading rules, OpenAnswer answer, TermMark mark) => mark.Outside is null
        ? rules.Floored(FloorPlace.TermGrade, mark.Doubts.Under(answer, mark.Grade!.Value))
        : mark.Grade!.Value;

    /// <summary>True when the lowest grade was used for a mark, or might have been.</summary>
    internal static bool FloorMatters(NumericalGrading rules, TermMark mark) =>
        mark.Outside is null && (mark.FloorUsed || mark.Grade < rules.MinimumGrade.Value || (mark.Grade == rules.MinimumGrade.Value && mark.BeforeFloor is null));

    private static FinalGradeResult Average(GradingPolicy policy, NumericalGrading rules, List<TermMark> used)
    {
        ExactNumber MeanUnder(FloorPlace place) => Mean(used.Select(mark => mark.Under(place, rules)));

        ExactNumber mean = MeanUnder(rules.FloorPlace.Value);
        bool floorMatters = used.Exists(mark => FloorMatters(rules, mark));
        FinalGradeResult result = Result(
            rules,
            mean,
            [.. used.Select(mark => mark.Term)],
            [
                .. CarriedReadings(rules, used, (_, grade) => Mean(used.Select(grade))),
                .. floorMatters ? FloorReadings(rules, MeanUnder) : [],
            ],
            Doubts.Merge(
            [
                AssumptionInForce.From(
                [
                    used.Count < policy.Terms.Value ? rules.PartYearUsesTermsTaught : null,
                    floorMatters ? rules.MinimumGrade : null,
                    floorMatters ? rules.FloorPlace : null,
                    used.Exists(mark => mark.Outside is not null) ? rules.OutsideGradesAreUsedAsGiven : null,
                ]),
                .. used.Select(mark => mark.Doubts.Assumptions),
            ]));
        return WithoutFloor(rules, result, MeanUnder(FloorPlace.Nowhere)) with
        {
            OutsideTerms = [.. used.Where(mark => mark.Outside is not null).Select(mark => mark.Term)],
        };
    }

    private static string? Problem(GradingPolicy policy, IReadOnlyList<TermMark> marks, IReadOnlyList<int> terms)
    {
        int last = policy.Terms.Value;
        if (terms.Count == 0 || terms.Any(term => term < 1 || term > last) || terms.Distinct().Count() != terms.Count)
        {
            return $"The terms taught are one or more of 1 to {last}, each once.";
        }

        if (marks.Select(mark => mark.Outside?.Problem()).FirstOrDefault(problem => problem is not null) is string outside)
        {
            return outside;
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
