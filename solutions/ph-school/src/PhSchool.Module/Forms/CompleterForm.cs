using barakoCMS.Models;
using PhSchool.Module.Features;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>One school year of senior high school that a learner spent in this school.</summary>
/// <param name="Passed">True when the learner stayed and every subject of it is passed.</param>
internal sealed record SeniorYear(int GradeLevel, int StartYear, bool Passed);

/// <param name="Member">The learner in the Grade 12 section.</param>
/// <param name="Years">Every senior high school year of the learner here up to this one.</param>
internal sealed record Completer(SectionMember Member, IReadOnlyList<SeniorYear> Years)
{
    public bool PassedGrade12 => Last(12);

    public bool IsComplete => PassedGrade12 && (!SeniorHighForms.CompletersPassedBothYearsHere.Value || Last(11));

    /// <summary>Null when the years do not follow each other, because the form does not say how it counts a year out of school.</summary>
    public bool? InTwoYears
    {
        get
        {
            var years = Years.Select(y => y.StartYear).Distinct().Order().ToList();
            return years.Count > 2 ? false : years.Count == 2 && years[1] == years[0] + 1 ? true : null;
        }
    }

    private bool Last(int gradeLevel) => Years.Where(y => y.GradeLevel == gradeLevel).MaxBy(y => y.StartYear) is { Passed: true };
}

/// <summary>The values of the list of learners with complete senior high school requirements, SF5B.</summary>
internal static class CompleterForm
{
    private const string NoCertificates = "National certificates are not kept here.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(
        [
            "school", "semester", "schoolYear", "section", "trackStrand", "course", "boys", "girls", "summary", "adviser", "schoolHead",
            .. new[] { "lrn", "name", "completedInTwoYears", "nationalCertificate" }.SelectMany(c => new[] { $"boys/{c}", $"girls/{c}" }),
        ],
        StringComparer.Ordinal);

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="section">The section of Grade 12.</param>
    /// <param name="everybody">Every enrolment in the section.</param>
    /// <param name="members">Who stayed, with their years, or null when the caller may not read grades.</param>
    public static FormContent Of(Content? profile, Section section, IReadOnlyList<SectionMember> everybody, IReadOnlyList<Completer>? members)
    {
        var school = SchoolHeading.Read(profile);
        var byMember = (members ?? []).Where(m => m.IsComplete).ToDictionary(m => m.Member);
        var (boys, girls) = SectionRoll.Staying([.. byMember.Keys]);
        IReadOnlyList<Completer> Listed(IReadOnlyList<SectionMember> of) => [.. of.Select(m => byMember[m])];
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("semester", Blank),
            ("schoolYear", Text(section.SchoolYear.ToString())),
            ("section", Text(section.Name)),
            ("trackStrand", Text(section.TrackStrand)),
            ("course", Blank),
            ("boys", List(Listed(boys).Select(ToRow))),
            ("girls", List(Listed(girls).Select(ToRow))),
            ("summary", Object(("completed", byMember.Count == 0 ? Blank : Counts(Listed(boys), Listed(girls))), ("certificates", Blank))),
            ("adviser", Text(section.AdviserName)),
            ("schoolHead", SchoolHeading.Head(school)));
        return new FormContent(values, [.. SectionRoll.LeftOut(everybody), .. Notes(members, byMember.Count)], [.. SchoolHeading.WhyBlank("school", school), .. WhyBlank(members is not null)]);
    }

    private static IEnumerable<FormNote> Notes(IReadOnlyList<Completer>? members, int listed)
    {
        if (members is null)
        {
            yield return new("boys", YearGrades.NotRead);
            yield break;
        }

        yield return new("boys", "Listed is who passed every subject of Grade 11 and of Grade 12 in this school. Look at anything else that has to be complete yourself.");
        var elsewhere = members.Count(m => m.PassedGrade12) - listed;
        if (elsewhere > 0)
        {
            yield return new("boys", $"Passed Grade 12 and not listed: {elsewhere.Counted("learner")}. Grade 11 is not on record here as passed. Add who is complete by hand.");
        }

        if (members.Count(m => !m.PassedGrade12) is > 0 and var others)
        {
            yield return new("boys", $"Not listed, because Grade 12 is not passed or not settled: {others.Counted("learner")}.");
        }
    }

    private static IEnumerable<FormNote> WhyBlank(bool read) =>
    [
        SectionRoll.NoAdviser,
        .. SectionRoll.Each("lrn", SectionRoll.NoLrn),
        .. SectionRoll.Each("completedInTwoYears", "The years here do not follow each other, and the form does not say how to count that."),
        .. SectionRoll.Each("nationalCertificate", NoCertificates),
        new("semester", SeniorStatus.NoSemester),
        new("summary.completed", read ? "Nobody is listed." : YearGrades.NotRead),
        new("summary.certificates", NoCertificates),
        new("trackStrand", SeniorStatus.NoTrack), new("course", SeniorStatus.NoCourse),
    ];

    private static FormData Counts(IReadOnlyList<Completer> boys, IReadOnlyList<Completer> girls) => Object(
        ("withinTwoYears", SeniorStatus.BySex(boys.Count(c => c.InTwoYears is true), girls.Count(c => c.InTwoYears is true))),
        ("moreThanTwoYears", SeniorStatus.BySex(boys.Count(c => c.InTwoYears is false), girls.Count(c => c.InTwoYears is false))),
        ("total", SeniorStatus.BySex(boys.Count, girls.Count)));

    private static FormData ToRow(Completer completer) => Object(
        ("lrn", Text(completer.Member.Learner.Lrn)),
        ("name", Text(SchoolHeading.FullName(completer.Member.Learner))),
        ("completedInTwoYears", Text(completer.InTwoYears switch { true => "Y", false => "N", _ => null })),
        ("nationalCertificate", Blank));
}
