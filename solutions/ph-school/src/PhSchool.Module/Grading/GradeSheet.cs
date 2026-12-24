using barakoCMS.Models;
using PhSchool.Module.Forms;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

internal sealed record SheetTerm(Guid Id, int Number, DateOnly StartsOn, DateOnly EndsOn, int? ClassDays);

internal sealed record SheetItem(Guid Id, Guid Class, Guid Term, string Title, string Component, decimal Highest, DateOnly GivenOn);

internal sealed record SheetExcuse(string Reason, Guid ApprovedBy);

internal sealed record SheetRating(string Code, string? Narrative);

/// <summary>What one learner has in one learning area for one term. Without a grade there is always a reason.</summary>
/// <param name="Mark">The grade as the rules read it.</param>
/// <param name="State">Whether there is one.</param>
/// <param name="Reasons">Why there is none.</param>
/// <param name="Result">The steps, when the grade was worked out from scores.</param>
/// <param name="Rating">The descriptive rating, where a grade level has one instead.</param>
internal sealed record TermOutcome(TermMark Mark, AnswerState State, IReadOnlyList<string> Reasons, TermGradeResult? Result = null, SheetRating? Rating = null)
{
    /// <summary>The class the learner was in before, when the grade is from there.</summary>
    public EarlierRecord? From { get; init; }

    /// <summary>What the head decided about this term.</summary>
    public MovedTermDecision? Decision { get; init; }

    /// <summary>True when the learner moved and nobody has decided yet what counts.</summary>
    public bool NeedsDecision { get; init; }

    public bool HasMark => Mark.Grade is not null || Rating is not null;
}

/// <summary>The end of the year for one learner: a final grade for each area, or why there is none.</summary>
internal sealed record YearEnd(IReadOnlyList<YearEndFinal> Areas, Answer<GeneralAverageResult> Average);

/// <param name="Counts">False for an area the school head left out, which this section does not teach.</param>
internal sealed record YearEndFinal(string Area, Answer<FinalGradeResult> Final, bool Counts);

/// <summary>
/// The records behind the grades of one section, and the grades worked out from them. Nothing computed is
/// ever stored, so a grade cannot disagree with its scores.
/// </summary>
internal sealed partial class GradeSheet
{
    public const string NoAdoption =
        "Nobody recorded whether the school adopted DepEd Order 015, s. 2026, so it is used as it is written. Enter a grading-policy for the school year.";

    public required Guid SectionId { get; init; }

    public required Section Section { get; init; }

    public required Guid? Adviser { get; init; }

    public required Answer<GradingPolicy> Policy { get; init; }

    /// <summary>False when nobody recorded what the school adopted, and the order as written is used.</summary>
    public required bool AdoptionRecorded { get; init; }

    public required IReadOnlyList<SheetTerm> Terms { get; init; }

    public required IReadOnlyList<SheetClass> Classes { get; init; }

    public required IReadOnlyList<SectionMember> Members { get; init; }

    /// <summary>Those who are in another section now.</summary>
    public required IReadOnlyList<SectionMember> Moved { get; init; }

    /// <summary>What the members have in classes they are not in now, by their enrolment.</summary>
    public required ILookup<Guid, EarlierRecord> Earlier { get; init; }

    public required IReadOnlyDictionary<(Guid Class, Guid Term, Guid Enrolment), MovedTermDecision> Decisions { get; init; }

    public required ILookup<(Guid Class, Guid Term), SheetItem> Items { get; init; }

    public required IReadOnlyDictionary<(Guid Item, Guid Enrolment), decimal> Scores { get; init; }

    public required IReadOnlyDictionary<(Guid Item, Guid Enrolment), SheetExcuse> Excuses { get; init; }

    public required IReadOnlyDictionary<(Guid Class, Guid Term, Guid Enrolment), (string School, int Grade, string Evidence)> Outside { get; init; }

    public required IReadOnlyDictionary<(Guid Class, Guid Term, Guid Enrolment), SheetRating> Ratings { get; init; }

    public required IReadOnlyDictionary<(Guid Class, Guid Enrolment), string> YearEndRatings { get; init; }

    /// <summary>The entry of each rating, the ones that were cleared too. A year-end rating has no term.</summary>
    public required IReadOnlyDictionary<(Guid Class, Guid? Term, Guid Enrolment), Guid> RatingEntries { get; init; }

    public required IReadOnlyDictionary<(Guid Class, Guid Term), TermState> States { get; init; }

    public bool IsDescriptive => Policy.IsGiven && Policy.Value.Descriptive is not null;

    public TermState StateOf(Guid taught, Guid term) => States.GetValueOrDefault((taught, term), TermState.NeverLocked);

    /// <summary>Every taught term of an area, held ones with their reason.</summary>
    public IReadOnlyList<TermMark> MarksOf(SheetClass taught, Guid enrolment) =>
    [
        .. (taught.TermsTaught ?? [.. Enumerable.Range(1, Policy.Value.Terms.Value)]).Select(number =>
            Terms.FirstOrDefault(t => t.Number == number) is { } term
                ? TermOf(taught, enrolment, term).Mark
                : new TermMark(number, null, $"The school has not entered term {number}.")),
    ];

    /// <summary>The areas in the order they are listed, each with its parts. An area taught as one class has none.</summary>
    public IEnumerable<(string Area, IReadOnlyList<SheetClass> Classes, bool HasParts)> Areas(Guid enrolment) => Classes.Concat(NotTaughtHere(enrolment))
        .GroupBy(c => c.Whole ?? c.Area, StringComparer.OrdinalIgnoreCase)
        .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
        .Select(g => (g.First().Whole ?? g.First().Area, (IReadOnlyList<SheetClass>)[.. g.OrderBy(c => c.Area, StringComparer.OrdinalIgnoreCase)], g.Any(c => c.Whole is not null)));

    /// <summary>The parts of one area say the units and terms of the whole area, so they count only when they agree.</summary>
    public static decimal? UnitsOf(IReadOnlyList<SheetClass> classes) => classes.Select(c => c.Units).Distinct().ToList() is [var only] ? only : null;

    /// <summary>Why the classes of one area cannot be put together, or null.</summary>
    public static string? PartsProblem(string area, IReadOnlyList<SheetClass> classes) =>
        classes.Any(c => c.Whole is not null) && classes.Any(c => c.Whole is null) ? $"{area} is taught to this section both whole and in parts."
        : classes.Select(c => string.Join(',', c.TermsTaught ?? [])).Distinct().Count() > 1 ? $"The classes of {area} name different terms taught."
        : null;

    public YearEnd YearEndOf(Guid enrolment)
    {
        var areas = new List<YearEndFinal>();
        var graded = new List<GradedArea>();
        foreach (var (area, classes, hasParts) in Areas(enrolment))
        {
            var final = FinalOf(area, classes, hasParts, enrolment);
            var counts = !IsLeftOut(classes, enrolment);
            areas.Add(new YearEndFinal(area, final, counts));
            if (!counts)
            {
                continue;
            }

            graded.Add(final.IsGiven ? GradedArea.From(area, final.Value, UnitsOf(classes)) : new GradedArea(area, null, UnitsOf(classes)));
        }

        return new YearEnd(areas, GeneralAverages.Compute(Policy.Value, graded));
    }

    private Answer<FinalGradeResult> FinalOf(string area, IReadOnlyList<SheetClass> classes, bool hasParts, Guid enrolment)
    {
        if (PartsProblem(area, classes) is { } problem)
        {
            return Answer<FinalGradeResult>.Refused(problem);
        }

        if (!hasParts)
        {
            return classes is [var only]
                ? FinalGrading.Compute(Policy.Value, MarksOf(only, enrolment), only.TermsTaught)
                : Answer<FinalGradeResult>.Refused($"{area} is taught to this section in {classes.Count} classes.");
        }

        var whole = CompositeGrading.Compute(
            Policy.Value, area, [.. classes.Select(c => new CompositePart(c.Area, MarksOf(c, enrolment)))], classes[0].TermsTaught);
        return whole.IsGiven ? whole.Value.Final : whole.NoAnswer<FinalGradeResult>();
    }
}

/// <summary>What an assessment counts for. The words are stored, and the rules know them by place.</summary>
internal static class AssessmentComponents
{
    public const string Written = "written-work";
    public const string Performance = "performance-task";
    public const string FirstSummative = "summative-test-1";
    public const string SecondSummative = "summative-test-2";
    public const string TermExam = "term-examination";

    public static readonly IReadOnlyList<string> All = [Written, Performance, FirstSummative, SecondSummative, TermExam];

    /// <summary>A term has one of each of these.</summary>
    public static bool IsExam(string component) => component is FirstSummative or SecondSummative or TermExam;
}
