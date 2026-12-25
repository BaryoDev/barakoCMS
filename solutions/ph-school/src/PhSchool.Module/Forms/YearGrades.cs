using System.Globalization;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>What the forms of the end of a year say of the grades. Every number is one the report card prints.</summary>
internal static class YearGrades
{
    public const string NotRead = "Grades are only for who may read the grades of every class.";
    public const string NoAverage = "There is no general average while a term is open, and none at a grade level that has ratings.";
    private const string OtherLevels = "The form counts by the descriptors of DepEd Order 8, s. 2015. The grading of this school year has others, so this table stays empty.";

    /// <summary>The word of the report card beside such a grade.</summary>
    private const string DidNotPass = "Did not pass";

    private const string NoneSettled = "It is not settled for any of these learners how the year ended.";

    /// <summary>The lines of the table of levels, which stay empty.</summary>
    private static readonly string[] Levels = ["didNotMeetExpectations", "fairlySatisfactory", "satisfactory", "verySatisfactory", "outstanding", "total"];

    public static FormData Average(EndOfYear? year) => Written(year?.Card?.GeneralAverage);

    /// <summary>The words the form prints over the column. A learner who has the Summer Remedial Class to take has none yet.</summary>
    public static FormData Action(EndOfYear? year) => Text(year?.Outcome switch
    {
        PromotionOutcome.Promoted => "PROMOTED",
        PromotionOutcome.ConditionallyPromoted => "CONDITIONAL",
        PromotionOutcome.Retained => "RETAINED",
        _ => null,
    });

    /// <summary>
    /// The learning areas with a final grade that did not pass. The result of a year without credit names every area, also
    /// one that was passed or has no final grade, and the forms ask for the ratings.
    /// </summary>
    public static IReadOnlyList<string> NotPassed(EndOfYear? year) => year?.Card is { PromotionResult: { } result } card
        ? [.. result.FailedAreas.Where(area => card.Rows.Any(r => string.Equals(r.Area, area, StringComparison.OrdinalIgnoreCase) && r.Remark == DidNotPass))]
        : [];

    /// <summary>Why somebody is retained or irregular with learning areas that did pass.</summary>
    /// <param name="status">What the form says of them.</param>
    /// <param name="years">The years of everybody on the form.</param>
    public static IEnumerable<FormNote> WithoutCredit(string status, IEnumerable<EndOfYear?> years)
    {
        var without = years.Count(y => y is { Outcome: PromotionOutcome.Retained, Card.PromotionResult: { } result } && result.FailedAreas.Count > NotPassed(y).Count);
        return without == 0
            ? []
            : [new("boys", $"{status}, because the school gave no credit for the year because of absences: {without.Counted("learner")}. Only what has a final grade that did not pass is listed.")];
    }

    /// <summary>A grade as a number, a rating as text, and nothing as a blank.</summary>
    public static FormData Written(string? printed) =>
        string.IsNullOrWhiteSpace(printed) ? Blank
        : int.TryParse(printed, NumberStyles.None, CultureInfo.InvariantCulture, out var grade) ? Number(grade)
        : Text(printed);

    /// <summary>
    /// How many boys and girls have each result, as SF5 and SF6 count them. Blank while no year of theirs has ended, because
    /// a zero would say that nobody was promoted.
    /// </summary>
    public static FormData Counts(IReadOnlyList<PromotionOutcome?> boys, IReadOnlyList<PromotionOutcome?> girls)
    {
        List<PromotionOutcome?> all = [.. boys, .. girls];
        var open = all.Count > 0 && all.TrueForAll(o => o is null or PromotionOutcome.SummerRemedialClass);
        FormData Of(PromotionOutcome outcome)
        {
            if (open)
            {
                return Blank;
            }

            var (male, female) = (boys.Count(o => o == outcome), girls.Count(o => o == outcome));
            return Object(("male", Number(male)), ("female", Number(female)), ("total", Number(male + female)));
        }

        return Object(
        [
            ("promoted", Of(PromotionOutcome.Promoted)), ("conditional", Of(PromotionOutcome.ConditionallyPromoted)), ("retained", Of(PromotionOutcome.Retained)),
            .. Levels.Select(l => (l, Blank)),
        ]);
    }

    /// <summary>Why the counts under a part of a form are blank.</summary>
    public static IEnumerable<FormNote> WhyBlank(string part, bool read) =>
        read ? [new(part, OtherLevels), .. new[] { "promoted", "conditional", "retained" }.Select(c => new FormNote($"{part}.{c}", NoneSettled))] : [new(part, NotRead)];

    /// <summary>Said beside counts that leave somebody out.</summary>
    public static IEnumerable<FormNote> Undecided(string part, IEnumerable<EndOfYear?> years)
    {
        var open = years.Where(y => y?.Outcome is null or PromotionOutcome.SummerRemedialClass).ToList();
        var remedial = open.Count(y => y?.Outcome == PromotionOutcome.SummerRemedialClass);
        if (remedial > 0)
        {
            yield return new FormNote(part, $"In no count, because the Summer Remedial Class comes first: {remedial.Counted("learner")}.");
        }

        if (open.Count > remedial)
        {
            yield return new FormNote(part, $"In no count, because it is not settled how the year ended: {(open.Count - remedial).Counted("learner")}. The report card says what is open.");
        }
    }
}
