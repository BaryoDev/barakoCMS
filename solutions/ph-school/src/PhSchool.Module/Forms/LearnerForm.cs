using barakoCMS.Models;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of a form about one learner over the years, such as SF10.</summary>
internal static class LearnerForm
{
    private const string NoFinals = "A year has final grades once every term is locked. A learning area that is not taught in the grade has none.";
    private const string NoCertificate = "The certification is empty. In it the school head says which grade the learner may enter.";

    /// <summary>The rows without a printed name on the form for junior high school.</summary>
    private const int MostOthers = 4;

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        "learner", "kindergarten", "elementary", "otherCredential", "records", "certificationOnFront", "certificationOnBack", "certifications",
        "records/school", "records/gradeLevel", "records/section", "records/schoolYear", "records/adviser", "records/areas", "records/otherAreas",
        "records/generalAverage", "records/generalRemarks", "records/remedial",
        "certifications/learnerName", "certifications/lrn", "certifications/eligibleForGrade", "certifications/schoolName", "certifications/schoolId",
        "certifications/schoolDivision", "certifications/lastSchoolYear", "certifications/date", "certifications/schoolHead",
    };

    /// <summary>The grades a form is for, where its name says so. The note on the form tells the person what was left out.</summary>
    private static readonly Dictionary<string, (int From, int To, string Level)> GradesByForm = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SF10-ES"] = (1, 6, "elementary school"),
        ["SF10-JHS"] = (7, 10, "junior high school"),
    };

    /// <param name="form">The name the form goes by, such as SF10-JHS.</param>
    /// <param name="profile">The school profile, or null.</param>
    /// <param name="learner">The learner.</param>
    /// <param name="enrolments">Every enrolment of the learner here.</param>
    /// <param name="sections">The sections of those enrolments, by id.</param>
    /// <param name="years">What each year came to, by enrolment, or null when the caller may not read grades.</param>
    public static FormContent Of(
        string form, Content? profile, Learner learner, IReadOnlyList<Enrolment> enrolments, IReadOnlyDictionary<Guid, Section> sections,
        IReadOnlyDictionary<Guid, EndOfYear>? years)
    {
        var school = SchoolHeading.Read(profile);
        var heading = SchoolHeading.Of(school);
        var attended = enrolments
            .Where(e => e.Status is EnrolmentStatus.Enrolled or EnrolmentStatus.Completed or EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped)
            .OrderBy(e => e.SchoolYear.StartYear)
            .ThenBy(e => e.EnrolledOn)
            .ToList();
        var ranged = GradesByForm.TryGetValue(form, out var grades);
        var records = attended.Where(e => !ranged || (e.GradeLevel.Value >= grades.From && e.GradeLevel.Value <= grades.To)).ToList();
        var values = Object(
            ("learner", Object(
                ("lastName", Text(learner.LastName)),
                ("firstName", Text(learner.FirstName)),
                ("nameExtension", Text(learner.NameExtension)),
                ("middleName", Text(learner.MiddleName)),
                ("lrn", Text(learner.Lrn)),
                ("birthDate", Date(learner.BirthDate)),
                ("sex", Text(learner.Sex.ToString())))),
            ("kindergarten", attended.Exists(e => e.GradeLevel.Value == 0 && e.Status == EnrolmentStatus.Completed) ? Kindergarten(school) : Blank),
            ("elementary", Blank),
            ("otherCredential", Blank),
            ("records", List(records.Select(e => ToRecord(e, heading, e.SectionId is { } id ? sections[Guid.Parse(id)] : null, years?.GetValueOrDefault(Guid.Parse(e.Id)), grades.To == 6)))),
            ("certificationOnFront", Blank),
            ("certificationOnBack", Blank),
            ("certifications", Blank));
        var omitted = ranged && records.Count < attended.Count
            ? new[] { new FormNote("records", $"Only Grades {grades.From} to {grades.To} are listed, which is {grades.Level}. Not listed: {(attended.Count - records.Count).Counted("other school year")}.") }
            : [];
        return new FormContent(
            values,
            [.. omitted, .. WithoutRow(records, years, grades.To == 6), new("records", "Only school years in this school are listed. Add the years in other schools from their records.")],
            [.. SchoolHeading.WhyBlank("records.school", school), .. WhyBlank, .. Grades.Select(g => new FormNote($"records.{g.Part}", years is null ? YearGrades.NotRead : g.Message))]);
    }

    private static readonly FormNote[] WhyBlank =
    [
        new("learner.lrn", "The learner has no LRN yet."),
        new("learner.nameExtension", "No name extension is recorded for the learner."),
        new("learner.middleName", "No middle name is recorded for the learner."),
        new("records.section", "The enrolment names no section."),
        new("records.adviser", "The section names no adviser."),
        new("kindergarten", "The learner did not finish Kindergarten in this school, or the school profile lacks it."),
        new("elementary", "The elementary school and its average are not kept here."),
        new("otherCredential", "Other credentials are not kept here."),
        new("certificationOnFront", NoCertificate),
        new("certificationOnBack", NoCertificate),
        new("certifications", NoCertificate),
    ];

    private static readonly FormNote[] Grades =
    [
        new("areas", NoFinals),
        new("otherAreas", "Every learning area with a final grade has a row of its own name, or there is no final grade yet."),
        new("generalAverage", YearGrades.NoAverage),
        new("generalRemarks", "It is not settled yet how the year ended. The report card says what is open."),
        new("remedial", "No mark of the Summer Remedial Class counts for this year. The days it ran are not kept here."),
    ];

    /// <summary>What a person has to write by hand, because the form has no row for it.</summary>
    private static IEnumerable<FormNote> WithoutRow(IReadOnlyList<Enrolment> records, IReadOnlyDictionary<Guid, EndOfYear>? years, bool elementary)
    {
        var names = records.Select(e => years?.GetValueOrDefault(Guid.Parse(e.Id))?.Card).OfType<ReportCard>()
            .SelectMany(card => AreaRows.Place(elementary, WithFinal(card)).Others.Skip(elementary ? 0 : MostOthers))
            .Select(row => row.Area.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 0 ? [] : [new FormNote("records", $"The form has no row for {string.Join(", ", names)}. Write the final grade by hand.")];
    }

    private static IReadOnlyList<CardRow> WithFinal(ReportCard card) => [.. card.Rows.Where(r => r.Final.Length > 0)];

    private static FormData Kindergarten(EntryReader? school) => Object(
        ("schoolName", Text(school?.Text("Name"))), ("schoolId", Text(school?.Text("SchoolId"))), ("schoolAddress", Text(school?.Text("Address"))));

    private static FormData ToRecord(Enrolment enrolment, FormData heading, Section? section, EndOfYear? year, bool elementary)
    {
        var (rows, others) = AreaRows.Place(elementary, year?.Card is { } card ? WithFinal(card) : []);
        return Object(
            ("school", heading),
            ("gradeLevel", Number(enrolment.GradeLevel.Value)),
            ("section", Text(section?.Name)),
            ("schoolYear", Text(enrolment.SchoolYear.ToString())),
            ("adviser", Text(section?.AdviserName)),
            ("areas", Object([.. AreaRows.Of(elementary).Select(row => (row, rows.TryGetValue(row, out var area) ? ToArea(area, year!.Card!) : Blank))])),
            ("otherAreas", elementary || others.Count == 0 ? Blank : List(others.Take(MostOthers).Select(area => Named(area, year!.Card!)))),
            ("generalAverage", YearGrades.Average(year)),
            ("generalRemarks", YearGrades.Action(year)),
            ("remedial", year?.Card?.PromotionResult?.Remedials is { Count: > 0 } remedials ? Object(("from", Blank), ("to", Blank), ("areas", List(remedials.Select(ToRemedial)))) : Blank));
    }

    // What a card with ratings says beside an area is a narrative, and the form asks there whether the learner passed.
    private static FormObject ToArea(CardRow area, ReportCard card) => Object(
        ("final", YearGrades.Written(area.Final)), ("remarks", card.IsDescriptive ? Blank : Text(area.Remark)));

    /// <summary>For a row without a printed name.</summary>
    private static FormData Named(CardRow area, ReportCard card) =>
        new FormObject(new Dictionary<string, FormData>(ToArea(area, card).Fields) { ["name"] = Text(area.Area.Trim()) });

    private static FormData ToRemedial(ClearedArea area) => Object(
        ("name", Text(area.Name)),
        ("final", Number(area.Remedial.FinalGrade)),
        ("mark", Number(area.Remedial.RemedialClassMark)),
        ("recomputed", area.Remedial.RecomputedFinalGrade is { } grade ? Number(grade) : Blank),
        ("remarks", Text(area.Remedial.Passed ? "Passed" : "Did not pass")));
}
