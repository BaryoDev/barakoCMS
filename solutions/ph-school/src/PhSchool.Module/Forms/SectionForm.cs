using barakoCMS.Models;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of the report on promotion of a section, SF5, and of the one for Kindergarten, SF5-K.</summary>
internal static class SectionForm
{
    private const string NoGrades = "It needs grades, and this version keeps no grades.";
    private const string NoScreening = "The scores of the kindergarten checklist are not kept here.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = Knows(["curriculum", "gradeLevel"], "lrn", "name", "generalAverage", "actionTaken", "areasNotMet");

    public static readonly IReadOnlySet<string> KnownOfKindergarten = Knows([], "number", "lrn", "name", "standardScore", "interpretation", "appraisal");

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="section">The section.</param>
    /// <param name="members">Every enrolment in the section.</param>
    public static FormContent Of(Content? profile, Section section, IReadOnlyList<SectionMember> members)
    {
        var school = SchoolHeading.Read(profile);
        var (boys, girls) = SectionRoll.Staying(members);
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("schoolYear", Text(section.SchoolYear.ToString())),
            ("curriculum", Blank),
            ("gradeLevel", Text(section.GradeLevel.ToString())),
            ("section", Text(section.Name)),
            ("boys", List(boys.Select(ToRow))),
            ("girls", List(girls.Select(ToRow))),
            ("learnerCount", SectionRoll.Counts(boys.Count, girls.Count)),
            ("summary", Blank),
            ("adviser", Text(section.AdviserName)),
            ("schoolHead", SchoolHeading.Head(school)));
        var kindergarten = section.GradeLevel.Value == 0;
        return new FormContent(values, [.. SectionRoll.LeftOut(members)],
        [
            .. SchoolHeading.WhyBlank("school", school), SectionRoll.NoAdviser,
            .. SectionRoll.Each("lrn", SectionRoll.NoLrn),
            .. new[] { "generalAverage", "actionTaken", "areasNotMet" }.SelectMany(c => SectionRoll.Each(c, NoGrades)),
            .. new[] { "standardScore", "interpretation", "appraisal" }.SelectMany(c => SectionRoll.Each(c, NoScreening)),
            new("summary", kindergarten ? NoScreening : NoGrades),
            new("curriculum", "The curriculum is not kept here."),
        ]);
    }

    private static FormData ToRow(SectionMember member, int place) => Object(
        ("number", Number(place + 1)),
        ("lrn", Text(member.Learner.Lrn)),
        ("name", Text(SchoolHeading.FullName(member.Learner))),
        ("generalAverage", Blank),
        ("actionTaken", Blank),
        ("areasNotMet", Blank),
        ("standardScore", Blank),
        ("interpretation", Blank),
        ("appraisal", Blank));

    private static HashSet<string> Knows(string[] more, params string[] columns) =>
    [
        "school", "schoolYear", "section", "boys", "girls", "learnerCount", "summary", "adviser", "schoolHead", .. more,
        .. columns.SelectMany(c => new[] { $"boys/{c}", $"girls/{c}" }),
    ];
}
