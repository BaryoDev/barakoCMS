using System.Globalization;
using System.Text.Json.Serialization;
using barakoCMS.Models;
using PhSchool.Module.Features;
using PhSchool.Module.Forms;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

internal sealed record SheetTerm(Guid Id, int Number, DateOnly StartsOn, DateOnly EndsOn, int? ClassDays)
{
    public static SheetTerm From(EntryReader term) =>
        new(term.EntryId, term.RequiredInt("Number"), term.RequiredDate("StartsOn"), term.RequiredDate("EndsOn"), term.Int("ClassDays"));
}

internal sealed record SheetItem(Guid Id, Guid Class, Guid Term, string Title, string Component, decimal Highest, DateOnly GivenOn);

internal sealed record SheetExcuse(string Reason, Guid ApprovedBy);

/// <param name="Code">As the rules write it.</param>
/// <param name="Narrative">What the teacher said about it.</param>
/// <param name="School">The other school that gave it.</param>
internal sealed record SheetRating(string Code, string? Narrative, string? School = null);

/// <summary>What another school gave for a term: a grade, or a rating at a level that has those.</summary>
internal sealed record SheetOutside(string School, int? Grade, string? Code, string Evidence);

/// <summary>What one learner has in one learning area for one term. Without a grade there is always a reason.</summary>
/// <param name="Mark">The grade as the rules read it.</param>
/// <param name="State">Whether there is one.</param>
/// <param name="Reasons">Why there is none.</param>
/// <param name="Work">The steps, when the grade was worked out from scores.</param>
/// <param name="Rating">The descriptive rating, where a grade level has one instead.</param>
internal sealed record TermOutcome(TermMark Mark, AnswerState State, IReadOnlyList<string> Reasons, GradeWork? Work = null, SheetRating? Rating = null)
{
    /// <summary>The class the learner was in before, when the grade is from there.</summary>
    public EarlierClass? From { get; init; }

    /// <summary>What the head decided about this term.</summary>
    public MovedTermDecision? Decision { get; init; }

    /// <summary>True when the learner moved and nobody has decided yet what counts.</summary>
    public bool NeedsDecision { get; init; }

    /// <summary>True when the term is locked where the grade is from. Only such a grade goes on a card or into the end of the year.</summary>
    [JsonIgnore]
    public bool IsLocked { get; init; }

    /// <summary>Set when the records of today would give another grade than the locked one.</summary>
    [JsonIgnore]
    public string? ChangedSince { get; init; }

    [JsonIgnore]
    public bool HasMark => Mark.Grade is not null || Rating is not null;

    /// <summary>This outcome as it was locked, beside what the records give now.</summary>
    /// <param name="today">What they give, or null when it cannot be said.</param>
    /// <param name="lockedIn">The class whose lock keeps it, as a person says it.</param>
    public TermOutcome Kept(TermOutcome? today, string lockedIn) => this with
    {
        IsLocked = true,
        ChangedSince = today is null || (today.Mark.Grade == Mark.Grade && today.Rating == Rating) ? null
            : $"The records behind this grade changed after the lock: today they give {today.Mark.Grade?.ToString(CultureInfo.InvariantCulture) ?? today.Rating?.Code ?? "no grade"}. To use them, reopen the term for {lockedIn}.",
    };
}

/// <summary>How a grade was worked out, in the words and numbers that are shown.</summary>
internal sealed record GradeWork(
    string? Descriptor, GradeSteps Steps, IReadOnlyList<OpenAnswer> Open, IReadOnlyList<OpenQuestion> Assumptions, IReadOnlyList<string> Warnings)
{
    public static GradeWork From(TermGradeResult result) => new(
        result.Descriptor?.English, GradeSteps.From(result), OpenAnswer.From(result.OtherReadings), OpenQuestion.From(result.Assumptions), result.Warnings);
}

/// <summary>The end of the year for one learner: a final grade for each area, or why there is none.</summary>
internal sealed record YearEnd(IReadOnlyList<YearEndFinal> Areas, Answer<GeneralAverageResult> Average);

/// <param name="Counts">False for an area the school head left out, which this section does not teach.</param>
internal sealed record YearEndFinal(string Area, Answer<FinalGradeResult> Final, bool Counts);

/// <summary>
/// The records behind the grades of one section, and the grades worked out from them. The grades of a locked term
/// are the ones that were kept with the lock, whatever became of the records since.
/// </summary>
internal sealed partial class GradeSheet
{
    public const string NoAdoption =
        "Nobody recorded whether the school adopted DepEd Order 015, s. 2026, so it is used as it is written. Record it in School set-up, under Years and terms.";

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

    public required IReadOnlyDictionary<(Guid Class, Guid Term, Guid Enrolment), SheetOutside> Outside { get; init; }

    public required IReadOnlyDictionary<(Guid Class, Guid Term, Guid Enrolment), SheetRating> Ratings { get; init; }

    public required IReadOnlyDictionary<(Guid Class, Guid Enrolment), string> YearEndRatings { get; init; }

    /// <summary>The entry of each rating, the ones that were cleared too. A year-end rating has no term.</summary>
    public required IReadOnlyDictionary<(Guid Class, Guid? Term, Guid Enrolment), Guid> RatingEntries { get; init; }

    public required IReadOnlyDictionary<(Guid Class, Guid Term), TermState> States { get; init; }

    /// <summary>What was kept by each lock that stands. A term locked before grades were kept has none.</summary>
    public required IReadOnlyDictionary<(Guid Class, Guid Term), KeptGrades> Locked { get; init; }

    /// <summary>What the school recorded about the rules it adopted, as it was entered.</summary>
    public required string Rules { get; init; }

    public bool IsDescriptive => Policy.IsGiven && Policy.Value.Descriptive is not null;

    /// <summary>What teachers record about a learner at this grade level, as it is said in a message.</summary>
    public string Records => IsDescriptive ? "ratings" : "scores";

    public TermState StateOf(Guid taught, Guid term) => States.GetValueOrDefault((taught, term), TermState.NeverLocked);

    /// <summary>Whether every class that teaches in a term has locked it.</summary>
    /// <param name="term">The term.</param>
    /// <param name="besides">A class that counts as locked, because it is being locked now.</param>
    public bool IsClosed(SheetTerm term, Guid? besides = null)
    {
        var teaching = Classes.Where(c => c.TermsTaught?.Contains(term.Number) != false).ToList();
        return teaching.Count > 0 && teaching.TrueForAll(c => c.Id == besides || StateOf(c.Id, term.Id).Locked);
    }

    /// <summary>
    /// Every taught term of an area for a card and the end of the year. A grade of a term that is not locked is not
    /// one of them, and a held one has its reason.
    /// </summary>
    public IReadOnlyList<TermMark> MarksOf(SheetClass taught, Guid enrolment) =>
    [
        .. (taught.TermsTaught ?? [.. Enumerable.Range(1, Policy.Value.Terms.Value)]).Select(number =>
            Terms.FirstOrDefault(t => t.Number == number) is { } term
                ? Final(TermOf(taught, enrolment, term))
                : new TermMark(number, null, $"The school has not entered term {number}.")),
    ];

    private static TermMark Final(TermOutcome outcome) =>
        outcome.IsLocked || outcome.Mark.Grade is null ? outcome.Mark : new TermMark(outcome.Mark.Term, null, "The term is not locked yet.");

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
