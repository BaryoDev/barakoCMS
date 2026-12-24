using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of a form about one section, such as SF5.</summary>
internal static class SectionForm
{
    private const string NoGrades = "Averages, actions taken and the summary are empty, because this version keeps no grades.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        "school", "schoolYear", "curriculum", "gradeLevel", "section", "boys", "girls", "learnerCount", "summary", "adviser", "schoolHead",
        "boys/lrn", "boys/name", "boys/generalAverage", "boys/actionTaken", "boys/areasNotMet",
        "girls/lrn", "girls/name", "girls/generalAverage", "girls/actionTaken", "girls/areasNotMet",
    };

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="section">The section.</param>
    /// <param name="members">Every enrolment in the section with its learner.</param>
    public static FormContent Of(Content? profile, Section section, IReadOnlyList<(Enrolment Enrolment, Learner Learner)> members)
    {
        var school = profile is null ? null : new EntryReader(profile, SchoolTypes.Profile);
        var listed = members
            .Where(m => m.Enrolment.Status is EnrolmentStatus.Enrolled or EnrolmentStatus.Completed)
            .Select(m => m.Learner)
            .OrderBy(l => l.LastName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.FirstName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Id, StringComparer.Ordinal)
            .ToLookup(l => l.Sex);
        var (boys, girls) = (listed[Sex.Male].ToList(), listed[Sex.Female].ToList());
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("schoolYear", Text(section.SchoolYear.ToString())),
            ("curriculum", Blank),
            ("gradeLevel", Text(section.GradeLevel.ToString())),
            ("section", Text(section.Name)),
            ("boys", List(boys.Select(ToRow))),
            ("girls", List(girls.Select(ToRow))),
            ("learnerCount", Object(("boys", Number(boys.Count)), ("girls", Number(girls.Count)), ("all", Number(boys.Count + girls.Count)))),
            ("summary", Blank),
            ("adviser", Text(section.AdviserName)),
            ("schoolHead", Text(SchoolMapper.ToName(school?.Text("SchoolHead")))));
        return new FormContent(values, [.. SchoolHeading.Notes("school", school), .. Notes(section, school, members.Count(m => HasLeft(m.Enrolment)))]);
    }

    private static FormData ToRow(Learner learner) => Object(
        ("lrn", Text(learner.Lrn)),
        ("name", Text(SchoolHeading.FullName(learner))),
        ("generalAverage", Blank),
        ("actionTaken", Blank),
        ("areasNotMet", Blank));

    private static bool HasLeft(Enrolment enrolment) => enrolment.Status is EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped;

    private static IEnumerable<FormNote> Notes(Section section, EntryReader? school, int left)
    {
        yield return new FormNote("summary", NoGrades);
        yield return new FormNote("curriculum", "The curriculum is empty, because it is not kept here.");
        if (left > 0)
        {
            yield return new FormNote("boys", $"{left} learner(s) who left are not listed. Whether the form should list them has not been checked against an official text.");
        }

        if (section.AdviserName is null)
        {
            yield return new FormNote("adviser", "The section names no adviser.");
        }

        if (school?.Text("SchoolHead") is null)
        {
            yield return new FormNote("schoolHead", "The school profile names no school head.");
        }
    }
}
