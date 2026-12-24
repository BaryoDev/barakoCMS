#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

public sealed record CompositePart(string Name, IReadOnlyList<TermMark> Marks);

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

        if ((AreaProblem(rules, area) ?? PartProblem([.. parts.Select(part => part.Name)])) is string problem)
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
        CompositeOrder other = rules.CompositeOrder.Value == CompositeOrder.TermsFirst ? CompositeOrder.PartsFirst : CompositeOrder.TermsFirst;
        return Answer<CompositeResult>.Given(new CompositeResult(
            termMarks,
            finals,
            final,
            held.Count > 0 ? null : MeanBy(other, rules.HalfRounding.Value, parts, terms).RoundToWhole(rules.HalfRounding.Value),
            [.. finals.Where(part => part.Final.IsGiven && !part.Final.Value.Passed).Select(part => part.Name)],
            Warnings(Find(rules, area)!, parts)));
    }

    /// <summary>
    /// For parts that arrive with final grades only. Their term grades are not known, so the other order
    /// cannot be worked out.
    /// </summary>
    public static Answer<FinalGradeResult> FromPartFinals(
        GradingPolicy policy, string area, IReadOnlyList<(string Name, int FinalGrade)> parts)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<FinalGradeResult>.Refused(TermGrading.NotNumerical(policy));
        }

        if ((AreaProblem(rules, area) ?? PartProblem([.. parts.Select(part => part.Name)])) is string problem)
        {
            return Answer<FinalGradeResult>.Refused(problem);
        }

        if (parts.Any(part => part.FinalGrade is < 0 or > 100))
        {
            return Answer<FinalGradeResult>.Refused("A final grade is 0 to 100.");
        }

        ExactNumber mean = FinalGrading.Mean(parts.Select(part => (ExactNumber)part.FinalGrade));
        IEnumerable<OtherReading> others =
        [
            new(rules.HalfRounding.Key, "an exact half goes up", rules.Floored(FloorPlace.FinalGrade, mean.RoundToWhole(HalfRounding.Up))),
            new(rules.HalfRounding.Key, "an exact half goes down", rules.Floored(FloorPlace.FinalGrade, mean.RoundToWhole(HalfRounding.Down))),
        ];
        return Answer<FinalGradeResult>.Given(FinalGrading.Result(
            rules,
            mean,
            [.. Enumerable.Range(1, policy.Terms.Value)],
            others,
            [rules.CompositeAreas, rules.CompositeOrder]));
    }

    private static string? AreaProblem(NumericalGrading rules, string area) => Find(rules, area) is null
        ? $"'{area}' is not named as an area graded in parts. The sources name {string.Join(" and ", rules.CompositeAreas.Value.Select(a => a.Name))}."
        : null;

    private static string? PartProblem(IReadOnlyList<string> names) =>
        names.Count < 2 || names.Select(name => name.Trim().ToUpperInvariant()).Distinct().Count() != names.Count
            ? "An area graded in parts needs at least two parts with different names."
            : null;

    public static CompositeArea? Find(NumericalGrading rules, string name) => rules.CompositeAreas.Value.FirstOrDefault(area =>
        area.OtherNames.Prepend(area.Name).Contains(name.Trim(), StringComparer.OrdinalIgnoreCase));

    private static TermMark TermOf(NumericalGrading rules, IReadOnlyList<CompositePart> parts, int term)
    {
        List<TermMark?> marks = [.. parts.Select(part => part.Marks.FirstOrDefault(mark => mark.Term == term))];
        if (marks.Exists(mark => mark?.Grade is null))
        {
            IEnumerable<string> missing = parts.Where((_, i) => marks[i]?.Grade is null).Select(part => part.Name);
            return new TermMark(term, null, $"Term {term} has no grade yet for {string.Join(" and ", missing)}.");
        }

        ExactNumber mean = FinalGrading.Mean(marks.Select(mark => (ExactNumber)mark!.Grade!.Value));
        ExactNumber before = FinalGrading.Mean(marks.Select(mark => (ExactNumber)(mark!.BeforeFloor ?? mark.Grade!.Value)));
        HalfRounding half = rules.HalfRounding.Value;
        return new TermMark(term, mean.RoundToWhole(half), BeforeFloor: before.RoundToWhole(half));
    }

    private static FinalGradeResult Final(
        GradingPolicy policy, NumericalGrading rules, IReadOnlyList<CompositePart> parts, IReadOnlyList<int> terms)
    {
        CompositeOrder chosen = rules.CompositeOrder.Value;
        IEnumerable<OtherReading> others =
            from order in new[] { chosen, chosen == CompositeOrder.TermsFirst ? CompositeOrder.PartsFirst : CompositeOrder.TermsFirst }
            from half in new[] { HalfRounding.Up, HalfRounding.Down }
            select new OtherReading(
                order == chosen ? rules.HalfRounding.Key : rules.CompositeOrder.Key,
                (order == CompositeOrder.TermsFirst ? "the parts are averaged each term first" : "the final grades of the parts are averaged")
                    + (half == HalfRounding.Up ? ", an exact half goes up" : ", an exact half goes down"),
                rules.Floored(FloorPlace.FinalGrade, MeanBy(order, half, parts, terms).RoundToWhole(half)));
        return FinalGrading.Result(
            rules,
            MeanBy(chosen, rules.HalfRounding.Value, parts, terms),
            terms,
            others,
            [
                rules.CompositeAreas,
                rules.CompositeOrder,
                terms.Count < policy.Terms.Value ? rules.PartYearUsesTermsTaught : null,
                parts.Any(part => part.Marks.Any(mark => mark.FloorUsed)) ? rules.FloorPlace : null,
            ]);
    }

    /// <summary>The unrounded last average. The averages before it are rounded, because each one is a printed grade.</summary>
    private static ExactNumber MeanBy(
        CompositeOrder order, HalfRounding half, IReadOnlyList<CompositePart> parts, IReadOnlyList<int> terms)
    {
        ExactNumber GradeOf(CompositePart part, int term) => part.Marks.First(mark => mark.Term == term).Grade!.Value;

        return order == CompositeOrder.TermsFirst
            ? FinalGrading.Mean(terms.Select(term =>
                (ExactNumber)FinalGrading.Mean(parts.Select(part => GradeOf(part, term))).RoundToWhole(half)))
            : FinalGrading.Mean(parts.Select(part =>
                (ExactNumber)FinalGrading.Mean(terms.Select(term => GradeOf(part, term))).RoundToWhole(half)));
    }

    private static List<string> Warnings(CompositeArea area, IReadOnlyList<CompositePart> parts)
    {
        bool asExpected = area.Parts.Count == 0
            || (parts.Count == area.Parts.Count && parts.All(part => area.Parts.Contains(part.Name.Trim(), StringComparer.OrdinalIgnoreCase)));
        return asExpected ? [] : [$"The described class record has the parts {string.Join(" and ", area.Parts)} for {area.Name}."];
    }
}
