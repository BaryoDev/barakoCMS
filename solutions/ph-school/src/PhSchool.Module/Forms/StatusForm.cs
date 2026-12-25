using System.Globalization;
using barakoCMS.Models;
using PhSchool.Module.Grading;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of the status of a senior high school section at the end of a year, SF5A.</summary>
internal static class StatusForm
{
    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(
        [
            "school", "semester", "schoolYear", "gradeLevel", "section", "trackStrand", "course", "boys", "girls", "summary", "adviser", "schoolHead",
            .. new[] { "lrn", "name", "backSubjects", "semesterStatus", "schoolYearStatus" }.SelectMany(c => new[] { $"boys/{c}", $"girls/{c}" }),
        ],
        StringComparer.Ordinal);

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="section">The section.</param>
    /// <param name="members">Every enrolment in the section.</param>
    /// <param name="years">What the year came to for each enrolment, or null when the caller may not read grades.</param>
    public static FormContent Of(Content? profile, Section section, IReadOnlyList<SectionMember> members, IReadOnlyDictionary<Guid, EndOfYear>? years)
    {
        EndOfYear? YearOf(SectionMember member) => years?.GetValueOrDefault(Guid.Parse(member.Enrolment.Id));
        IReadOnlyList<bool?> StatusOf(IReadOnlyList<SectionMember> of) => [.. of.Select(m => SeniorStatus.IsRegular(YearOf(m)))];
        var school = SchoolHeading.Read(profile);
        var (boys, girls) = SectionRoll.Staying(members);
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("semester", Blank),
            ("schoolYear", Text(section.SchoolYear.ToString())),
            ("gradeLevel", Text(section.GradeLevel.Value.ToString(CultureInfo.InvariantCulture))),
            ("section", Text(section.Name)),
            ("trackStrand", Text(section.TrackStrand)),
            ("course", Blank),
            ("boys", List(boys.Select(m => ToRow(m, YearOf(m))))),
            ("girls", List(girls.Select(m => ToRow(m, YearOf(m))))),
            ("summary", Object(
                ("firstSemester", Blank), ("secondSemester", Blank), ("schoolYear", years is null ? Blank : SeniorStatus.Counts(StatusOf(boys), StatusOf(girls))))),
            ("adviser", Text(section.AdviserName)),
            ("schoolHead", SchoolHeading.Head(school)));
        List<EndOfYear?> listed = [.. boys.Concat(girls).Select(YearOf)];
        IEnumerable<FormNote> ofTheYears = [SeniorStatus.Meaning("boys"), .. YearGrades.Undecided("boys", listed), .. YearGrades.WithoutCredit("Irregular", listed)];
        return new FormContent(
            values,
            [.. SectionRoll.LeftOut(members), .. years is null ? [] : ofTheYears],
            [.. SchoolHeading.WhyBlank("school", school), .. WhyBlank(years is not null)]);
    }

    private static IEnumerable<FormNote> WhyBlank(bool read) =>
    [
        SectionRoll.NoAdviser,
        .. SectionRoll.Each("lrn", SectionRoll.NoLrn),
        .. SectionRoll.Each("backSubjects", read ? "These learners have no subject with a final grade that did not pass, or it is not settled yet." : YearGrades.NotRead),
        .. SectionRoll.Each("semesterStatus", SeniorStatus.NoSemester),
        .. SectionRoll.Each("schoolYearStatus", read ? "It is not settled yet how the year ended for these learners. The report card says what is open." : YearGrades.NotRead),
        .. new[] { "semester", "summary.firstSemester", "summary.secondSemester" }.Select(p => new FormNote(p, SeniorStatus.NoSemester)),
        new("summary.schoolYear", SeniorStatus.WhyNoCounts(read)),
        new("trackStrand", SeniorStatus.NoTrack), new("course", SeniorStatus.NoCourse),
    ];

    private static FormData ToRow(SectionMember member, EndOfYear? year) => Object(
        ("lrn", Text(member.Learner.Lrn)),
        ("name", Text(SchoolHeading.FullName(member.Learner))),
        ("backSubjects", Text(string.Join(", ", SeniorStatus.BackSubjects(year)))),
        ("semesterStatus", Blank),
        ("schoolYearStatus", SeniorStatus.Word(SeniorStatus.IsRegular(year))));
}
