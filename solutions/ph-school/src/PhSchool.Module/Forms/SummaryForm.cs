using barakoCMS.Models;
using PhSchool.Module.Grading;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>A learner of the school at the end of a year.</summary>
internal sealed record YearMember(int GradeLevel, bool IsBoy, EndOfYear Year, string? TrackStrand = null);

/// <summary>The values of the report of a whole school at the end of a year, SF6.</summary>
internal static class SummaryForm
{
    /// <summary>The form has one column for each of six grade levels.</summary>
    public const int Columns = 6;

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal) { "school", "schoolYear", "schoolHead", "grades" };

    /// <summary>The first grade level of the copy a grade level is on.</summary>
    public static int FirstOf(int gradeLevel) => gradeLevel > Columns ? Columns + 1 : 1;

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="year">The school year.</param>
    /// <param name="first">1 for Grades 1 to 6, and 7 for Grades 7 to 12.</param>
    /// <param name="members">Who is enrolled or finished, at every grade level, or null when the caller may not read grades.</param>
    public static FormContent Of(Content? profile, SchoolYear year, int first, IReadOnlyList<YearMember>? members)
    {
        var school = SchoolHeading.Read(profile);
        var listed = members?.Where(m => m.GradeLevel >= first && m.GradeLevel < first + Columns).ToList();
        var totals = listed is null ? Blank : Counts(listed);
        var values = Object(
            ("school", SchoolHeading.Of(school) is FormObject heading ? new FormObject(new Dictionary<string, FormData>(heading.Fields) { ["totals"] = totals }) : Object(("totals", totals))),
            ("schoolYear", Text(year.ToString())),
            ("schoolHead", SchoolHeading.Head(school)),
            ("grades", listed is null ? Blank : List(Enumerable.Range(first, Columns).Select(g => Counts([.. listed.Where(m => m.GradeLevel == g)])))));
        return new FormContent(
            values, [.. Notes(first, members, listed)], [.. SchoolHeading.WhyBlank("school", school), .. YearGrades.WhyBlank("grades", listed is not null), .. YearGrades.WhyBlank("school.totals", listed is not null)]);
    }

    private static IEnumerable<FormNote> Notes(int first, IReadOnlyList<YearMember>? members, List<YearMember>? listed)
    {
        yield return new("grades", $"This copy is for Grades {first} to {first + Columns - 1}. A school with Grades 1 to 6 and 7 to 12 fills two copies.");
        if (members is null || listed is null)
        {
            yield break;
        }

        if (members.Any(m => m.GradeLevel > 0 && !listed.Contains(m)))
        {
            yield return new("grades", $"The school has the other grade levels too. Fill a copy for Grades {(first == 1 ? "7 to 12" : "1 to 6")} as well.");
        }

        foreach (var open in YearGrades.Undecided("grades", listed.Select(m => m.Year)))
        {
            yield return open;
        }
    }

    private static FormData Counts(IReadOnlyList<YearMember> members) =>
        YearGrades.Counts(OutcomesOf(members.Where(m => m.IsBoy)), OutcomesOf(members.Where(m => !m.IsBoy)));

    private static IReadOnlyList<PromotionOutcome?> OutcomesOf(IEnumerable<YearMember> members) => [.. members.Select(m => m.Year.Outcome)];
}
