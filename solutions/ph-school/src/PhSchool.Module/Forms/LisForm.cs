using barakoCMS.Models;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of the list of learners DepEd made for private schools to send to the LIS.</summary>
internal static class LisForm
{
    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(
        [
            "school", "learners",
            .. new[]
            {
                "lrn", "lastName", "firstName", "middleName", "nameExtension", "sex", "birthDate", "gradeLevel", "section", "firstAttendance", "address", "guardian", "gastpe",
            }.Select(c => $"learners/{c}"),
        ],
        StringComparer.Ordinal);

    public static FormContent Of(Content? profile, IReadOnlyList<LisEntry> learners)
    {
        var school = SchoolHeading.Read(profile);
        return new FormContent(
            Object(("school", SchoolHeading.Of(school)), ("learners", List(learners.Select(ToRow)))),
            [
                new("learners", "DepEd made this file for school year 2015-2016. Nobody has confirmed that it still takes it, so ask your division office first."),
                new("learners", "Run the LIS check before you send it. It says what is missing or would be refused."),
            ],
            [
                .. SchoolHeading.WhyBlank("school", school),
                new("learners.lrn", SectionRoll.NoLrn),
                new("learners.middleName", "No middle name is recorded for these learners."),
                new("learners.nameExtension", "No name extension is recorded for these learners."),
                new("learners.section", "These enrolments name no section."),
                new("learners.firstAttendance", "The first day these learners were present is not on record."),
                new("learners.address", "The school keeps an address as one line, and the file wants a province, a town and a barangay from its own list."),
                new("learners.guardian", "No parent or guardian, or no relationship, is on record for these learners."),
                new("learners.gastpe", "The file does not say which programmes count and for which year, so choose it by hand."),
            ]);
    }

    private static FormData ToRow(LisEntry entry) => Object(
        ("lrn", Text(entry.Learner.Lrn)),
        ("lastName", Text(entry.Learner.LastName)),
        ("firstName", Text(entry.Learner.FirstName)),
        ("middleName", Text(entry.Learner.MiddleName)),
        ("nameExtension", Text(entry.Learner.NameExtension)),
        ("sex", Text(entry.Learner.Sex == Sex.Male ? "M" : "F")),
        ("birthDate", Date(entry.Learner.BirthDate)),
        ("gradeLevel", Text(entry.Enrolment.GradeLevel.ToString())),
        ("section", Text(entry.Section?.Name)),
        ("firstAttendance", Date(entry.FirstAttendance)),
        ("address", Blank),
        ("guardian", Object(("name", Text(entry.Guardian?.RequiredText("Name"))), ("relationship", Text(entry.Guardian?.Text("Relationship"))))),
        ("gastpe", Blank));
}
