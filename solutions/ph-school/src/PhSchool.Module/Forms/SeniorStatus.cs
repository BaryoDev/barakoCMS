using PhSchool.Module.Grading;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Grading;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The words and counts of the senior high school forms at the end of a school year.</summary>
internal static class SeniorStatus
{
    public const string NoSemester = "The form asks about a semester. The school has three terms, and a term is not a semester, so nothing is written here.";
    public const string NoTrack = "The section names no track and strand yet. Enter it in School set-up, under Sections.";
    public const string NoCourse = "The course is not kept here.";
    private const string NoneSettled = "It is not settled for any of these learners how the year ended.";

    /// <summary>Null while it is not settled how the year ended.</summary>
    public static bool? IsRegular(EndOfYear? year) => !SeniorHighForms.RegularIsEverySubjectOfTheYear.Value ? null : year?.Outcome switch
    {
        PromotionOutcome.Promoted => SeniorHighForms.RemedialClassMakesRegular.Value || year.Card?.PromotionResult?.Remedials is not { Count: > 0 },
        PromotionOutcome.ConditionallyPromoted or PromotionOutcome.Retained => false,
        _ => null,
    };

    public static FormData Word(bool? regular) => Text(regular switch { true => "Regular", false => "Irregular", _ => null });

    /// <summary>
    /// The subjects with a final grade that is not passed. One passed in the Summer Remedial Class is none, and neither is one
    /// with a passing grade in a year without credit, because the form asks for the ratings.
    /// </summary>
    public static IReadOnlyList<string> BackSubjects(EndOfYear? year)
    {
        if (year?.Card is not { PromotionResult: { } result } card)
        {
            return [];
        }

        var cleared = result.Remedials.Where(r => r.Remedial.Passed).Select(r => r.Name);
        return [.. result.FailedAreas.Except(cleared, StringComparer.OrdinalIgnoreCase)
            .Where(area => !card.Rows.Any(r => string.Equals(r.Area, area, StringComparison.OrdinalIgnoreCase) && r.Remark == "Passed"))];
    }

    /// <summary>Blank while nobody's year is settled, because a zero would say that nobody is irregular.</summary>
    public static FormData Counts(IReadOnlyList<bool?> boys, IReadOnlyList<bool?> girls)
    {
        List<bool?> all = [.. boys, .. girls];
        return all.Count > 0 && all.TrueForAll(r => r is null)
            ? Blank
            : Object(
                ("regular", BySex(boys.Count(r => r is true), girls.Count(r => r is true))),
                ("irregular", BySex(boys.Count(r => r is false), girls.Count(r => r is false))),
                ("total", BySex(boys.Count(r => r is not null), girls.Count(r => r is not null))));
    }

    public static FormData BySex(int male, int female) => Object(("male", Number(male)), ("female", Number(female)), ("total", Number(male + female)));

    public static string WhyNoCounts(bool read) => read ? NoneSettled : YearGrades.NotRead;

    /// <summary>Said of every form that has these words.</summary>
    public static FormNote Meaning(string part) => new(
        part, "Regular means that every subject of the school year is passed, also after the Summer Remedial Class. The form says it of two semesters, so ask your division office whether it takes that.");
}
