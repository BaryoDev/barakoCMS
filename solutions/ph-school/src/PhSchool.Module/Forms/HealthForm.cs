using barakoCMS.Models;
using PhSchool.Module.Loading;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of the health and nutrition report of one section, SF8.</summary>
internal static class HealthForm
{
    private const string NoTables = "The official tables that sort a child by BMI and by height for age are not held here, so nobody is sorted.";
    private const string NotMeasured = "These learners have no measuring recorded.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        "school", "gradeLevel", "section", "trackStrand", "schoolYear", "boys", "girls", "summary", "assessedOn", "assessedBy", "certifiedBy", "reviewedBy",
        "boys/lrn", "boys/name", "boys/birthDate", "boys/age", "boys/weightKg", "boys/heightM", "boys/heightSquared", "boys/bmi", "boys/bmiCategory", "boys/heightForAge", "boys/remarks",
        "girls/lrn", "girls/name", "girls/birthDate", "girls/age", "girls/weightKg", "girls/heightM", "girls/heightSquared", "girls/bmi", "girls/bmiCategory", "girls/heightForAge", "girls/remarks",
    };

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="section">The section.</param>
    /// <param name="members">Every enrolment in the section.</param>
    /// <param name="measured">The measurings of those enrolments, oldest first.</param>
    /// <param name="asOf">The last day to look at, or null for the latest measuring of each learner.</param>
    public static FormContent Of(
        Content? profile, Section section, IReadOnlyList<SectionMember> members, IReadOnlyList<HealthRecord> measured, DateOnly? asOf)
    {
        var school = SchoolHeading.Read(profile);
        var (boys, girls) = SectionRoll.Staying(members);
        var latest = measured.Where(r => asOf is null || r.MeasuredOn <= asOf).GroupBy(r => r.Enrolment).ToDictionary(g => g.Key, g => g.Last());
        var shown = boys.Concat(girls).Select(m => latest.GetValueOrDefault(Guid.Parse(m.Enrolment.Id))).OfType<HealthRecord>().ToList();
        var days = shown.Select(r => r.MeasuredOn).Distinct().ToList();
        FormData Row(SectionMember m) => ToRow(m.Learner, latest.GetValueOrDefault(Guid.Parse(m.Enrolment.Id)));
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("gradeLevel", section.GradeLevel.Value == 0 ? Text(section.GradeLevel.ToString()) : Number(section.GradeLevel.Value)),
            ("section", Text(section.Name)),
            ("trackStrand", Text(section.TrackStrand)),
            ("schoolYear", Text(section.SchoolYear.ToString())),
            ("boys", List(boys.Select(Row))),
            ("girls", List(girls.Select(Row))),
            ("summary", Blank),
            ("assessedOn", days is [var one] ? Date(one) : Blank),
            ("assessedBy", Blank),
            ("certifiedBy", Blank),
            ("reviewedBy", Blank));
        return new FormContent(values, [.. SectionRoll.LeftOut(members), .. Rounded(shown)], [.. SchoolHeading.WhyBlank("school", school), .. WhyBlank(days.Count)]);
    }

    /// <summary>Height squared and BMI are the units the blank prints over the columns: m², and kg/m².</summary>
    private static FormData ToRow(Learner learner, HealthRecord? measured)
    {
        var metres = measured?.HeightCm / 100m;
        return Object(
            ("lrn", Text(learner.Lrn)),
            ("name", Text(SchoolHeading.FullName(learner))),
            ("birthDate", Date(learner.BirthDate)),
            ("age", Blank),
            ("weightKg", Number(measured?.WeightKg)),
            ("heightM", Number(metres)),
            ("heightSquared", Number(metres * metres)),
            ("bmi", Number(measured is null ? null : Math.Round(measured.WeightKg / (metres!.Value * metres.Value), 2, MidpointRounding.AwayFromZero))),
            ("bmiCategory", Blank),
            ("heightForAge", Blank),
            ("remarks", Text(measured?.Remarks)));
    }

    private static IEnumerable<FormNote> Rounded(IReadOnlyList<HealthRecord> shown) =>
        shown.Count == 0 ? [] : [new FormNote("boys", "BMI is rounded to two decimals. The blank prints no rule for that.")];

    private static IEnumerable<FormNote> WhyBlank(int days) =>
    [
        .. SectionRoll.Each("lrn", SectionRoll.NoLrn),
        .. SectionRoll.Each("age", "The blank does not say on which day the age is counted."),
        .. new[] { "weightKg", "heightM", "heightSquared", "bmi" }.SelectMany(c => SectionRoll.Each(c, NotMeasured)),
        .. new[] { "bmiCategory", "heightForAge" }.SelectMany(c => SectionRoll.Each(c, NoTables)),
        .. SectionRoll.Each("remarks", "Nothing was remarked for these learners."),
        new("summary", NoTables),
        new("trackStrand", "The section names no track and strand. Only senior high school has one."),
        new("assessedOn", days == 0 ? "Nobody in the section has been measured." : "The learners were measured on more than one day. Choose the day the form is about."),
        new("assessedBy", "Who measured the learners is not kept here."),
        new("certifiedBy", "The blank does not say who certifies it."),
        new("reviewedBy", "The blank does not say who reviews it."),
    ];
}
