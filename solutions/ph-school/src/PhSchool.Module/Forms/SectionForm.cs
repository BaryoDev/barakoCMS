using barakoCMS.Models;
using PhSchool.Module.Grading;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of the report on promotion of a section, SF5, and of the one for Kindergarten, SF5-K.</summary>
internal static class SectionForm
{
    private const string NoAction = "It is not settled yet how the year ended for these learners. The report card says what is open.";
    private const string NothingFailed = "These learners have no learning area with a final grade that did not pass, or it is not settled yet.";
    private const string NoScreening = "The scores of the kindergarten checklist are not kept here.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = Knows(["curriculum", "gradeLevel"], "lrn", "name", "generalAverage", "actionTaken", "areasNotMet");

    public static readonly IReadOnlySet<string> KnownOfKindergarten = Knows([], "number", "lrn", "name", "standardScore", "interpretation", "appraisal");

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="section">The section.</param>
    /// <param name="members">Every enrolment in the section.</param>
    /// <param name="years">What the year came to for each enrolment, or null when the caller may not read grades.</param>
    public static FormContent Of(Content? profile, Section section, IReadOnlyList<SectionMember> members, IReadOnlyDictionary<Guid, EndOfYear>? years)
    {
        EndOfYear? YearOf(SectionMember member) => years?.GetValueOrDefault(Guid.Parse(member.Enrolment.Id));
        IReadOnlyList<PromotionOutcome?> OutcomesOf(IReadOnlyList<SectionMember> of) => [.. of.Select(m => YearOf(m)?.Outcome)];
        var school = SchoolHeading.Read(profile);
        var (boys, girls) = SectionRoll.Staying(members);
        var kindergarten = section.GradeLevel.Value == 0;
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("schoolYear", Text(section.SchoolYear.ToString())),
            ("curriculum", Blank),
            ("gradeLevel", Text(section.GradeLevel.ToString())),
            ("section", Text(section.Name)),
            ("boys", List(boys.Select((m, i) => ToRow(m, i, YearOf(m))))),
            ("girls", List(girls.Select((m, i) => ToRow(m, i, YearOf(m))))),
            ("learnerCount", SectionRoll.Counts(boys.Count, girls.Count)),
            ("summary", years is null || kindergarten ? Blank : YearGrades.Counts(OutcomesOf(boys), OutcomesOf(girls))),
            ("adviser", Text(section.AdviserName)),
            ("schoolHead", SchoolHeading.Head(school)));
        List<EndOfYear?> listed = [.. boys.Concat(girls).Select(YearOf)];
        return new FormContent(values, [.. SectionRoll.LeftOut(members), .. years is null ? [] : YearGrades.Undecided("boys", listed).Concat(YearGrades.WithoutCredit("Retained", listed))],
        [
            .. SchoolHeading.WhyBlank("school", school), SectionRoll.NoAdviser,
            .. SectionRoll.Each("lrn", SectionRoll.NoLrn),
            .. new[] { ("generalAverage", YearGrades.NoAverage), ("actionTaken", NoAction), ("areasNotMet", NothingFailed) }
                .SelectMany(c => SectionRoll.Each(c.Item1, years is null ? YearGrades.NotRead : c.Item2)),
            .. new[] { "standardScore", "interpretation", "appraisal" }.SelectMany(c => SectionRoll.Each(c, NoScreening)),
            .. kindergarten ? [new FormNote("summary", NoScreening)] : YearGrades.WhyBlank("summary", years is not null),
            new("curriculum", "The curriculum is not kept here."),
        ]);
    }

    private static FormData ToRow(SectionMember member, int place, EndOfYear? year) => Object(
        ("number", Number(place + 1)),
        ("lrn", Text(member.Learner.Lrn)),
        ("name", Text(SchoolHeading.FullName(member.Learner))),
        ("generalAverage", YearGrades.Average(year)),
        ("actionTaken", YearGrades.Action(year)),
        ("areasNotMet", Text(string.Join(", ", YearGrades.NotPassed(year)))),
        ("standardScore", Blank),
        ("interpretation", Blank),
        ("appraisal", Blank));

    private static HashSet<string> Knows(string[] more, params string[] columns) =>
    [
        "school", "schoolYear", "section", "boys", "girls", "learnerCount", "summary", "adviser", "schoolHead", .. more,
        .. columns.SelectMany(c => new[] { $"boys/{c}", $"girls/{c}" }),
    ];
}
