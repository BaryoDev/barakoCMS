#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

public sealed record CompositePart(string Name, IReadOnlyList<TermMark> Marks);

/// <param name="Doubts">What is open about the final grade. Left out, it is judged by the grade alone.</param>
public sealed record PartFinal(string Name, int FinalGrade, Doubts? Doubts = null);

public sealed record CompositePartResult(string Name, Answer<FinalGradeResult> Final);

/// <param name="Terms">The grade of the whole area for each term. A term with a part missing is held.</param>
/// <param name="OtherOrder">The final grade when the averages are taken in the order the policy did not choose.</param>
/// <param name="FailedParts">Parts below the passing mark. They do not fail the learner when the area passes.</param>
public sealed record CompositeResult(
    IReadOnlyList<TermMark> Terms,
    IReadOnlyList<CompositePartResult> Parts,
    Answer<FinalGradeResult> Final,
    int? OtherOrder,
    IReadOnlyList<string> FailedParts,
    IReadOnlyList<string> Warnings);

/// <summary>A learning area graded in parts, such as MAPEH.</summary>
public static class CompositeGrading
{
    public static Answer<CompositeResult> Compute(
        GradingPolicy policy, string area, IReadOnlyList<CompositePart> parts, IReadOnlyList<int>? termsTaught = null)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<CompositeResult>.Refused(TermGrading.NotNumerical(policy));
        }

        if ((AreaProblem(rules, area) ?? PartProblem(policy, area, [.. parts.Select(part => part.Name)])) is string problem)
        {
            return Answer<CompositeResult>.Refused(problem);
        }

        List<CompositePartResult> finals =
            [.. parts.Select(part => new CompositePartResult(part.Name, FinalGrading.Compute(policy, part.Marks, termsTaught)))];
        if (finals.Find(part => part.Final.State == AnswerState.Refused) is CompositePartResult refused)
        {
            return Answer<CompositeResult>.Refused([.. refused.Final.Reasons.Select(reason => $"{refused.Name}: {reason}")]);
        }

        IReadOnlyList<int> terms = termsTaught ?? [.. Enumerable.Range(1, policy.Terms.Value)];
        List<TermMark> termMarks = [.. terms.Select(term => TermOf(rules, parts, term))];
        List<string> held = [.. finals.Where(part => !part.Final.IsGiven)
            .SelectMany(part => part.Final.Reasons.Select(reason => $"{part.Name}: {reason}"))];
        Answer<FinalGradeResult> final = held.Count > 0
            ? Answer<FinalGradeResult>.Held(held)
            : Answer<FinalGradeResult>.Given(Final(policy, rules, parts, terms));
        return Answer<CompositeResult>.Given(new CompositeResult(
            termMarks,
            finals,
            final,
            held.Count > 0 ? null : MeanBy(Other(rules), rules.HalfRounding.Value, parts, terms, Printed(rules)).RoundToWhole(rules.HalfRounding.Value),
            [.. finals.Where(part => part.Final.IsGiven && !part.Final.Value.Passed).Select(part => part.Name)],
            Warnings(policy, Find(rules, area)!, parts)));
    }

    /// <summary>
    /// For parts that arrive with final grades only. Their term grades are not known, so the other order
    /// cannot be worked out.
    /// </summary>
    public static Answer<FinalGradeResult> FromPartFinals(GradingPolicy policy, string area, IReadOnlyList<PartFinal> parts)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<FinalGradeResult>.Refused(TermGrading.NotNumerical(policy));
        }

        if ((AreaProblem(rules, area) ?? PartProblem(policy, area, [.. parts.Select(part => part.Name)])) is string problem)
        {
            return Answer<FinalGradeResult>.Refused(problem);
        }

        if (parts.Any(part => part.FinalGrade is < 0 or > 100))
        {
            return Answer<FinalGradeResult>.Refused("A final grade is 0 to 100.");
        }

        List<Doubts> doubts = [.. parts.Select(part => part.Doubts ?? Doubts.OfPrinted(rules, part.FinalGrade))];
        ExactNumber MeanUnder(OpenAnswer answer) => FinalGrading.Mean(parts.Select((part, i) => doubts[i].Under(answer, part.FinalGrade)));

        ExactNumber mean = FinalGrading.Mean(parts.Select(part => part.FinalGrade));
        FinalGradeResult result = FinalGrading.Result(
            rules,
            mean,
            [.. Enumerable.Range(1, policy.Terms.Value)],
            [
                .. Doubts.AnswersIn(rules, doubts).Select(answer => new OtherReading(
                    answer.Key, answer.Choice, rules.Floored(FloorPlace.FinalGrade, MeanUnder(answer).RoundToWhole(answer.HalfIn(rules))))),
            ],
            Doubts.Merge([AssumptionInForce.From([rules.CompositeAreas, rules.CompositeOrder]), .. doubts.Select(open => open.Assumptions)]));
        return Answer<FinalGradeResult>.Given(
            FinalGrading.WithoutFloor(rules, result, MeanUnder(new OpenAnswer(rules.MinimumGrade.Key, Doubts.NoFloor))));
    }

    private static string? AreaProblem(NumericalGrading rules, string area) => Find(rules, area) is null
        ? $"'{area}' is not named as an area graded in parts. The sources name {string.Join(" and ", rules.CompositeAreas.Value.Select(a => a.Name))}."
        : null;

    private static string? PartProblem(GradingPolicy policy, string area, IReadOnlyList<string> names)
    {
        string? twice = names.GroupBy(name => name.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(name => name.Count() > 1)?.Key;
        if (LearningAreas.IsMapeh(area))
        {
            twice ??= names.SelectMany(name => (LearningAreas.PartOfMapeh(name, policy.GradeLevel) ?? "").Select(part => (Part: part, Name: name)))
                .GroupBy(covered => covered.Part)
                .FirstOrDefault(covered => covered.Count() > 1)?.Last().Name;
        }

        return twice is not null ? $"{twice.Trim()} would count twice in {area}. Give each part once."
            : names.Count < 2 ? "An area graded in parts needs at least two parts with different names."
            : null;
    }

    public static CompositeArea? Find(NumericalGrading rules, string name) =>
        rules.CompositeAreas.Value.FirstOrDefault(area => LearningAreas.OneName(area.Name) == LearningAreas.OneName(name));

    private static TermMark TermOf(NumericalGrading rules, IReadOnlyList<CompositePart> parts, int term)
    {
        List<TermMark?> marks = [.. parts.Select(part => part.Marks.FirstOrDefault(mark => mark.Term == term))];
        if (marks.Exists(mark => mark?.Grade is null))
        {
            IEnumerable<string> missing = parts.Where((_, i) => marks[i]?.Grade is null).Select(part => part.Name);
            return new TermMark(term, null, $"Term {term} has no grade yet for {string.Join(" and ", missing)}.");
        }

        ExactNumber mean = FinalGrading.Mean(marks.Select(mark => mark!.Grade!.Value));
        ExactNumber before = FinalGrading.Mean(marks.Select(mark => mark!.Under(FloorPlace.Nowhere, rules)));
        HalfRounding half = rules.HalfRounding.Value;
        return new TermMark(term, mean.RoundToWhole(half), BeforeFloor: before.RoundToWhole(half));
    }

    private static FinalGradeResult Final(
        GradingPolicy policy, NumericalGrading rules, IReadOnlyList<CompositePart> parts, IReadOnlyList<int> terms)
    {
        CompositeOrder chosen = rules.CompositeOrder.Value;
        HalfRounding rounding = rules.HalfRounding.Value;
        ExactNumber MeanUnder(FloorPlace place) => MeanBy(chosen, rounding, parts, terms, mark => mark.Under(place, rules));

        List<TermMark> marks = [.. parts.SelectMany(part => part.Marks).Where(mark => mark.Grade is not null)];
        bool floorMatters = marks.Exists(mark => FinalGrading.FloorMatters(rules, mark));
        FinalGradeResult result = FinalGrading.Result(
            rules,
            MeanUnder(rules.FloorPlace.Value),
            terms,
            [
                .. FinalGrading.CarriedReadings(rules, marks, (half, grade) => MeanBy(chosen, half, parts, terms, grade)),
                .. OrderReadings(rules, parts, terms, marks),
                .. floorMatters ? FinalGrading.FloorReadings(rules, MeanUnder) : [],
            ],
            Doubts.Merge(
            [
                AssumptionInForce.From(
                [
                    rules.CompositeAreas,
                    rules.CompositeOrder,
                    terms.Count < policy.Terms.Value ? rules.PartYearUsesTermsTaught : null,
                    floorMatters ? rules.MinimumGrade : null,
                    floorMatters ? rules.FloorPlace : null,
                    marks.Exists(mark => mark.Outside is not null) ? rules.OutsideGradesAreUsedAsGiven : null,
                ]),
                .. marks.Select(mark => mark.Doubts.Assumptions),
            ]));
        return FinalGrading.WithoutFloor(rules, result, MeanUnder(FloorPlace.Nowhere)) with
        {
            OutsideTerms = [.. marks.Where(mark => mark.Outside is not null).Select(mark => mark.Term).Distinct().Order()],
        };
    }

    /// <summary>The same readings with the averages taken in the order the policy did not choose.</summary>
    private static IEnumerable<OtherReading> OrderReadings(
        NumericalGrading rules, IReadOnlyList<CompositePart> parts, IReadOnlyList<int> terms, IReadOnlyList<TermMark> marks)
    {
        CompositeOrder other = Other(rules);
        string words = other == CompositeOrder.TermsFirst ? "the parts are averaged each term first" : "the final grades of the parts are averaged";
        return FinalGrading.CarriedReadings(rules, marks, (half, grade) => MeanBy(other, half, parts, terms, grade))
            .Select(reading => reading with { Key = rules.CompositeOrder.Key, Choice = $"{words}, {reading.Choice}" });
    }

    private static CompositeOrder Other(NumericalGrading rules) =>
        rules.CompositeOrder.Value == CompositeOrder.TermsFirst ? CompositeOrder.PartsFirst : CompositeOrder.TermsFirst;

    private static Func<TermMark, int> Printed(NumericalGrading rules) => mark => mark.Under(rules.FloorPlace.Value, rules);

    /// <summary>The unrounded last average. The averages before it are rounded, because each one is a printed grade.</summary>
    private static ExactNumber MeanBy(
        CompositeOrder order,
        HalfRounding half,
        IReadOnlyList<CompositePart> parts,
        IReadOnlyList<int> terms,
        Func<TermMark, int> grade)
    {
        int GradeOf(CompositePart part, int term) => grade(part.Marks.First(mark => mark.Term == term));

        return order == CompositeOrder.TermsFirst
            ? FinalGrading.Mean(terms.Select(term => FinalGrading.Mean(parts.Select(part => GradeOf(part, term))).RoundToWhole(half)))
            : FinalGrading.Mean(parts.Select(part => FinalGrading.Mean(terms.Select(term => GradeOf(part, term))).RoundToWhole(half)));
    }

    private static List<string> Warnings(GradingPolicy policy, CompositeArea area, IReadOnlyList<CompositePart> parts)
    {
        string Covers(string name) => LearningAreas.PartOfMapeh(name, policy.GradeLevel) ?? name;

        bool asExpected = area.Parts.Count == 0
            || area.Parts.Select(Covers).Order(StringComparer.Ordinal).SequenceEqual(parts.Select(part => Covers(part.Name)).Order(StringComparer.Ordinal));
        return asExpected ? [] : [$"The described class record has the parts {string.Join(" and ", area.Parts)} for {area.Name}."];
    }
}
