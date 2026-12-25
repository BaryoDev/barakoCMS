using barakoCMS.Models;
using PhSchool.Module.Features;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>
/// The values of the two permanent records of senior high school. Both work out every final grade and average from the
/// grades of two quarters in a semester. A term is neither, so no grade is ever written on them.
/// </summary>
internal static class SeniorRecordForm
{
    private const string ByHand = "It is not kept here. Write it by hand.";
    private const string OwnLists = "The form takes a track or subject only as its own lists spell it, and asks for the semester. Choose it in Excel.";

    private static readonly string[] Common =
        ["learner", "eligibility", "semesters", "trackAccomplished", "awards", "graduatedOn", "remarks", "issuedOn", "otherSubjects"];

    private static readonly string[] CommonOfASemester = ["school", "schoolYear", "section", "remarks", "adviser", "authorizedPerson", "checkedOn"];

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = Knows(["academicElectives", "techProElectives", "confirmedBy", "confirmedOn"], ["track", "electives", "remediation"]);

    /// <summary>The same for the form of the curriculum before.</summary>
    public static readonly IReadOnlySet<string> KnownOfTheOlder = Knows(
        ["certifiedBy", "certifiedOn", "substitutions", "specializedSubjects"], ["gradeLevel", "semester", "trackStrand", "subjects", "remedial"]);

    /// <param name="older">True for the form of the curriculum before the strengthened one, where a whole block is one semester.</param>
    /// <param name="profile">The school profile, or null.</param>
    /// <param name="learner">The learner.</param>
    /// <param name="enrolments">Every enrolment of the learner here.</param>
    /// <param name="sections">The sections of those enrolments, by id.</param>
    public static FormContent Of(
        bool older, Content? profile, Learner learner, IReadOnlyList<Enrolment> enrolments, IReadOnlyDictionary<Guid, Section> sections)
    {
        var senior = enrolments.Where(e => e.GradeLevel.Value > 10).ToList();
        var stayed = senior.Where(e => e.Status is EnrolmentStatus.Enrolled or EnrolmentStatus.Completed).OrderBy(e => e.SchoolYear.StartYear).ToLookup(e => e.GradeLevel.Value);
        var school = SchoolHeading.Read(profile);
        var heading = school is null ? Blank : Object(("name", Text(school.RequiredText("Name"))), ("id", Text(school.Text("SchoolId"))));
        var halves = new[] { 11, 12 }.SelectMany(g => Enumerable.Repeat(stayed[g].LastOrDefault() is { } year ? ToHalf(year, heading, sections) : Blank, 2)).ToList();
        var writesYears = !older && stayed.Count > 0;
        var values = Object(
        [
            ("learner", Object(
                ("lastName", Text(learner.LastName)), ("firstName", Text(learner.FirstName)), ("middleName", Text(learner.MiddleName)),
                ("nameExtension", Text(learner.NameExtension)), ("lrn", Text(learner.Lrn)), ("birthDate", Date(learner.BirthDate)),
                ("sex", Text(learner.Sex.ToString())), ("shsAdmissionDate", Blank))),
            ("semesters", writesYears ? List(halves) : Blank),
            .. (older ? KnownOfTheOlder : Known).Where(k => k is not ("learner" or "semesters") && !k.Contains('/')).Select(k => (k, Blank)),
        ]);
        return new FormContent(values, [.. writesYears ? Notes(senior, stayed) : []], [.. SchoolHeading.WhyBlank("semesters.school", school), .. WhyBlank(older, NoYear(stayed))]);
    }

    private static FormData ToHalf(Enrolment year, FormData school, IReadOnlyDictionary<Guid, Section> sections)
    {
        var section = year.SectionId is { } id ? sections[Guid.Parse(id)] : null;
        return Object(
            ("school", school), ("schoolYear", Text(year.SchoolYear.ToString())), ("section", Text(section?.Name)), ("adviser", Text(section?.AdviserName)),
            ("track", Blank), ("electives", Blank), ("remarks", Blank), ("authorizedPerson", Blank), ("checkedOn", Blank), ("remediation", Blank));
    }

    private static IEnumerable<FormNote> Notes(IReadOnlyList<Enrolment> senior, ILookup<int, Enrolment> stayed)
    {
        yield return new(
            "semesters",
            "The form has two semesters in a year and the school has three terms. The school, school year, section and adviser stand in both halves of a year. Write the subjects and grades by hand, the way your division office wants them.");
        yield return new("semesters", "If the learner came or changed section within a year, correct the half where that was not so yet.");
        if (senior.Count(e => e.Status is EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped) is > 0 and var left)
        {
            yield return new("semesters", $"Not written, because the learner left within the year: {left.Counted("school year")}. Write it by hand.");
        }

        if (stayed.Any(g => g.Count() > 1))
        {
            yield return new("semesters", "The learner took a grade level twice. The form has room for one year of it, and the last one is written.");
        }
    }

    private static string NoYear(ILookup<int, Enrolment> stayed) => (stayed.Contains(11), stayed.Contains(12)) switch
    {
        (true, false) => "There is no year of Grade 12 here that can be written, so its two halves stay empty.",
        (false, true) => "There is no year of Grade 11 here that can be written, so its two halves stay empty.",
        _ => "The learner has no year of senior high school here that can be written.",
    };

    private static IEnumerable<FormNote> WhyBlank(bool older, string noYear) =>
    [
        new("learner.lrn", "The learner has no LRN yet."),
        new("learner.nameExtension", "No name extension is recorded for the learner."),
        new("learner.middleName", "No middle name is recorded for the learner."),
        new("learner.shsAdmissionDate", "The day of admission to senior high school is not kept apart from the enrolments. Write it by hand."),
        new("semesters", older
            ? "Every block of this form is one semester with two quarters. The school has three terms, and a term is not a semester, so the blocks stay empty."
            : noYear),
        new("semesters.section", "The enrolment names no section."),
        new("semesters.adviser", "The section names no adviser."),
        new("semesters.electives", OwnLists), new("semesters.track", OwnLists), new("academicElectives", OwnLists), new("techProElectives", OwnLists),
        new("semesters.remediation", "The form asks for the class of one semester. The school keeps the Summer Remedial Class of the whole year."),
        .. new[]
        {
            "eligibility", "trackAccomplished", "awards", "graduatedOn", "remarks", "issuedOn", "otherSubjects", "confirmedBy", "confirmedOn", "certifiedBy", "certifiedOn",
            "substitutions", "specializedSubjects", "semesters.remarks", "semesters.authorizedPerson", "semesters.checkedOn",
        }.Select(p => new FormNote(p, ByHand)),
    ];

    private static HashSet<string> Knows(string[] more, string[] ofASemester) =>
        [.. Common, .. more, .. CommonOfASemester.Concat(ofASemester).Select(c => $"semesters/{c}")];
}
