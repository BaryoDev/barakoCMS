using barakoCMS.Models;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of the report of a whole school at the end of a year, SF6.</summary>
internal static class SummaryForm
{
    private const string NoGrades = "It counts learners by the result of their grades, and this version keeps no grades.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal) { "school", "schoolYear", "schoolHead", "grades" };

    public static FormContent Of(Content? profile, SchoolYear year)
    {
        var school = SchoolHeading.Read(profile);
        var values = Object(
            ("school", SchoolHeading.Of(school) is FormObject heading ? new FormObject(new Dictionary<string, FormData>(heading.Fields) { ["totals"] = Blank }) : Blank),
            ("schoolYear", Text(year.ToString())),
            ("schoolHead", SchoolHeading.Head(school)),
            ("grades", Blank));
        return new FormContent(
            values,
            [new("grades", "The form has six columns, for Grades 1 to 6 or 7 to 12. A school with both fills two copies.")],
            [.. SchoolHeading.WhyBlank("school", school), new("grades", NoGrades), new("school.totals", NoGrades)]);
    }
}
