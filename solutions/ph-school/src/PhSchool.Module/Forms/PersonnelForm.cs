using barakoCMS.Models;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>Somebody who teaches a class or advises a section, as the school wrote the name there.</summary>
/// <param name="Subjects">Each subject with the sections it is taught to.</param>
internal sealed record Teacher(string? Name, IReadOnlyList<(string Subject, IReadOnlyList<Section> Sections)> Subjects, IReadOnlyList<Section> Advises);

/// <summary>The values of the report on school personnel, SF7. Only what the classes and sections say of a teacher is filled in.</summary>
internal static class PersonnelForm
{
    private const string NotKept = "Records of staff are not kept here, so write it by hand.";
    private const string NoHours = "The hours of a class are not kept here.";

    private static readonly string[] NotKeptOfAPerson = ["employeeNumber", "sex", "fundSource", "position", "appointment", "degree", "major", "minor", "remarks", "averageMinutesPerDay"];

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(
        [
            "school", "schoolYear", "schoolHead", "updatedOn", "personnel", "teachingItems", "nonTeachingItems", "otherAppointments", "semester",
            .. NotKeptOfAPerson.Concat(["name", "assignments", "firstSemester", "secondSemester", "advisory", "ancillary"]).Select(c => $"personnel/{c}"),
        ],
        StringComparer.Ordinal);

    public static FormContent Of(Content? profile, SchoolYear year, IReadOnlyList<Teacher> teachers, DateOnly today)
    {
        var school = SchoolHeading.Read(profile);
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("schoolYear", Text(year.ToString())),
            ("schoolHead", SchoolHeading.Head(school)),
            ("updatedOn", Date(today)),
            ("semester", Blank), ("teachingItems", Blank), ("nonTeachingItems", Blank), ("otherAppointments", Blank),
            ("personnel", List(teachers.OrderBy(t => t.Name ?? "~", StringComparer.OrdinalIgnoreCase).Select(ToRow))));
        return new FormContent(
            values,
            [
                new("personnel", "Only who teaches a class or advises a section is listed, by name. The form asks for the highest position first, and for everybody else who works in the school. Put that right by hand."),
            ],
            [
                .. SchoolHeading.WhyBlank("school", school),
                .. new[] { "teachingItems", "nonTeachingItems", "otherAppointments" }.Concat(NotKeptOfAPerson.Select(c => $"personnel.{c}")).Select(p => new FormNote(p, NotKept)),
                new("semester", "The school keeps terms, and semesters are not kept here."),
                new("personnel.name", "The class or the section names no teacher."),
                new("personnel.assignments", $"These places are for more subjects. {NoHours}"),
                new("personnel.firstSemester", "The school keeps terms, and which semester a class belongs to is not kept here."),
                new("personnel.secondSemester", "The school keeps terms, and which semester a class belongs to is not kept here."),
                new("personnel.advisory", $"These teachers advise no section. {NoHours}"),
                new("personnel.ancillary", "Other work of a teacher is not kept here."),
            ]);
    }

    private static FormData ToRow(Teacher teacher) => Object(
    [
        ("name", Text(teacher.Name)),
        ("assignments", List(teacher.Subjects.Select(s => Load(s.Subject, s.Sections)))),
        ("firstSemester", Blank), ("secondSemester", Blank), ("ancillary", Blank),
        ("advisory", teacher.Advises.Count == 0 ? Blank : Load(null, teacher.Advises)),
        .. NotKeptOfAPerson.Select(c => (c, Blank)),
    ]);

    private static FormData Load(string? subject, IReadOnlyList<Section> sections) => Object(
    [
        .. subject is null ? Array.Empty<(string, FormData)>() : [("subject", Text(subject))],
        ("sections", Text(string.Join(", ", sections.Select(s => $"{(s.GradeLevel.Value == 0 ? "K" : s.GradeLevel.Value)} {s.Name}")))),
        ("days", Blank), ("from", Blank), ("to", Blank), ("minutesPerWeek", Blank),
    ]);
}
