using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of a form about one learner over the years, such as SF10.</summary>
internal static class LearnerForm
{
    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        "learner", "elementary", "otherCredential", "records", "certificationOnFront", "certificationOnBack",
        "records/school", "records/gradeLevel", "records/section", "records/schoolYear", "records/adviser", "records/areas", "records/otherAreas",
        "records/generalAverage", "records/generalRemarks", "records/remedial",
    };

    /// <summary>The grades a form is for, where its name says so. The note on the form tells the person what was left out.</summary>
    private static readonly Dictionary<string, (int From, int To, string Level)> GradesByForm = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SF10-JHS"] = (7, 10, "junior high school"),
    };

    /// <param name="form">The name the form goes by, such as SF10-JHS.</param>
    /// <param name="profile">The school profile, or null.</param>
    /// <param name="learner">The learner.</param>
    /// <param name="enrolments">Every enrolment of the learner here.</param>
    /// <param name="sections">The sections of those enrolments, by id.</param>
    public static FormContent Of(
        string form, Content? profile, Learner learner, IReadOnlyList<Enrolment> enrolments, IReadOnlyDictionary<Guid, Section> sections)
    {
        var school = profile is null ? null : new EntryReader(profile, SchoolTypes.Profile);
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
            ("elementary", Blank),
            ("otherCredential", Blank),
            ("records", List(records.Select(e => ToRecord(e, heading, e.SectionId is { } id ? sections[Guid.Parse(id)] : null)))),
            ("certificationOnFront", Blank),
            ("certificationOnBack", Blank));
        var omitted = ranged && records.Count < attended.Count
            ? new[] { new FormNote("records", $"Only Grades {grades.From} to {grades.To} are listed, which is {grades.Level}. {attended.Count - records.Count} other school year(s) here are not.") }
            : [];
        return new FormContent(values, [.. SchoolHeading.Notes("records", school), .. omitted, .. Always]);
    }

    private static readonly FormNote[] Always =
    [
        new("records", "Ratings, remarks and remedial classes are empty, because this version keeps no grades."),
        new("records", "Only school years in this school are listed. Add the years in other schools from their records."),
        new("elementary", "The elementary school and its average are empty, because they are not kept here."),
        new("otherCredential", "Other credentials are empty, because they are not kept here."),
        new("certificationOnFront", "The certification is empty. It says which grade the learner may enter, and that needs grades."),
    ];

    private static FormData ToRecord(Enrolment enrolment, FormData heading, Section? section) => Object(
        ("school", heading),
        ("gradeLevel", Number(enrolment.GradeLevel.Value)),
        ("section", Text(section?.Name)),
        ("schoolYear", Text(enrolment.SchoolYear.ToString())),
        ("adviser", Text(section?.AdviserName)),
        ("areas", Blank),
        ("otherAreas", Blank),
        ("generalAverage", Blank),
        ("generalRemarks", Blank),
        ("remedial", Blank));
}
