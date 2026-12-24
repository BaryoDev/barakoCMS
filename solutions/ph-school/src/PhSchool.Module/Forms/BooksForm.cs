using barakoCMS.Models;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of the report on books issued and returned, SF3. The learners are filled in, and the books are written by hand.</summary>
internal static class BooksForm
{
    private const string NoBooks = "The books a learner gets are not kept here, so write them by hand.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        "school", "schoolYear", "gradeLevel", "section", "adviser", "books", "boys", "girls", "semester", "trackStrand", "course",
        "boys/name", "boys/books", "boys/remarks", "girls/name", "girls/books", "girls/remarks",
    };

    public static FormContent Of(Content? profile, Section section, IReadOnlyList<SectionMember> members)
    {
        var school = SchoolHeading.Read(profile);
        var (boys, girls) = SectionRoll.Staying(members);
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("schoolYear", Text(section.SchoolYear.ToString())),
            ("gradeLevel", Text(section.GradeLevel.ToString())),
            ("section", Text(section.Name)),
            ("adviser", Text(section.AdviserName)),
            ("books", Blank),
            ("boys", List(boys.Select(ToRow))),
            ("girls", List(girls.Select(ToRow))),
            ("semester", Blank), ("trackStrand", Blank), ("course", Blank));
        return new FormContent(values, [.. SectionRoll.LeftOut(members)],
        [
            .. SchoolHeading.WhyBlank("school", school), SectionRoll.NoAdviser, new("books", NoBooks),
            .. SectionRoll.Each("books", NoBooks), .. SectionRoll.Each("remarks", NoBooks),
            new("semester", "The school keeps terms, and semesters are not kept here."),
            new("trackStrand", "The track, strand and course are not kept here."), new("course", "The track, strand and course are not kept here."),
        ]);
    }

    private static FormData ToRow(SectionMember member) => Object(("name", Text(SchoolHeading.FullName(member.Learner))), ("books", Blank), ("remarks", Blank));
}
