using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Attendance;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>One learner of the register, with what the caller may see of the learner and of the parents and guardians.</summary>
internal sealed record RegisterEntry(SectionMember Member, EntryReader Learner, IReadOnlyList<EntryReader> Guardians, bool TransferredIn, DateOnly? FirstAttendance);

/// <summary>The first and the last day of a school year, as far as the school has entered them.</summary>
internal sealed record YearDays(DateOnly? StartsOn, DateOnly? EndsOn, DateOnly AgeOn, DateOnly Today);

/// <summary>The values of the register of one section, SF1.</summary>
internal static class RegisterForm
{
    private const string NotKept = "It is not kept here.";
    private const string OneLine = "The school keeps an address as one line, and it stands whole in the column for the street.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(
        [
            "school", "schoolYear", "gradeLevel", "section", "adviser", "boys", "girls", "learnerCount", "registered", "schoolYearBegins", "schoolYearEnds",
            "semester", "semesterBegins", "semesterEnds", "trackStrand", "course",
            .. new[]
            {
                "lrn", "name", "sex", "birthDate", "age", "motherTongue", "ethnicGroup", "religion", "address", "father", "mother", "guardian",
                "contactNumber", "learningModality", "remarks",
            }.SelectMany(c => new[] { $"boys/{c}", $"girls/{c}" }),
        ],
        StringComparer.Ordinal);

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="section">The section.</param>
    /// <param name="listed">Everybody whose enrolment names the section, also who left the school.</param>
    /// <param name="stays">When each learner was in the section, also of those who are in another one now.</param>
    /// <param name="year">The days of the school year.</param>
    public static FormContent Of(Content? profile, Section section, IReadOnlyList<RegisterEntry> listed, IReadOnlyList<MonthStay> stays, YearDays year)
    {
        var school = SchoolHeading.Read(profile);
        var byMember = listed.ToDictionary(e => e.Member);
        var (boys, girls) = SectionRoll.BySex(listed.Select(e => e.Member));
        // The official form is for senior high school and counts a semester.
        var senior = section.GradeLevel.Value > 10;
        var begins = !senior && year.StartsOn is { } first && first <= year.Today ? MonthForm.OnTheRegister(stays, first) : null;
        var ends = !senior && year.EndsOn is { } last && last <= year.Today ? MonthForm.OnTheRegister(stays, last) : null;
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("schoolYear", Text(section.SchoolYear.ToString())),
            ("gradeLevel", Text(section.GradeLevel.ToString())),
            ("section", Text(section.Name)),
            ("adviser", Text(section.AdviserName)),
            ("boys", List(boys.Select(m => ToRow(byMember[m], year)))),
            ("girls", List(girls.Select(m => ToRow(byMember[m], year)))),
            ("learnerCount", MonthForm.BySexOf(boys.Count, girls.Count)),
            ("registered", Object(
                ("schoolYearBegins", Counted(begins)), ("schoolYearEnds", Counted(ends)), ("semesterBegins", Blank), ("semesterEnds", Blank))),
            ("schoolYearBegins", Date(senior ? null : year.StartsOn)),
            ("schoolYearEnds", Date(senior ? null : year.EndsOn)),
            ("semester", Blank), ("semesterBegins", Blank), ("semesterEnds", Blank), ("trackStrand", Blank), ("course", Blank));
        return new FormContent(values, [.. Notes(listed, stays, year)], [.. SchoolHeading.WhyBlank("school", school), .. WhyBlank(year)]);
    }

    private static FormData Counted(BySex<int>? learners) => learners is { } l ? MonthForm.BySexOf(l.Male, l.Female) : Blank;

    private static FormData ToRow(RegisterEntry entry, YearDays year)
    {
        var learner = entry.Member.Learner;
        var father = entry.Guardians.FirstOrDefault(g => Is(g, "father"));
        var guardian = entry.Guardians.FirstOrDefault(g => !Is(g, "father") && !Is(g, "mother"));
        return Object(
            ("lrn", Text(learner.Lrn)),
            ("name", Text(SchoolHeading.FullName(learner))),
            ("sex", Text(learner.Sex == Sex.Male ? "M" : "F")),
            ("birthDate", Date(learner.BirthDate)),
            ("age", Number(AgeOn(learner.BirthDate, year.AgeOn))),
            ("motherTongue", Text(entry.Learner.Text("MotherTongue"))),
            ("ethnicGroup", Blank),
            ("religion", Blank),
            ("address", Object(("street", Text(entry.Learner.Text("Address"))), ("barangay", Blank), ("municipality", Blank), ("province", Blank))),
            ("father", Text(father?.RequiredText("Name"))),
            ("mother", Text(entry.Learner.Text("MothersMaidenName"))),
            ("guardian", Object(("name", Text(guardian?.RequiredText("Name"))), ("relationship", Text(guardian?.Text("Relationship"))))),
            ("contactNumber", Text(entry.Guardians.Select(g => g.Text("Phone")).FirstOrDefault(p => p is not null))),
            ("learningModality", Blank),
            ("remarks", Text(Remarks(entry))));
    }

    /// <summary>The codes the form explains at its foot. It also asks for the name of the other school, which an enrolment does not hold.</summary>
    private static string? Remarks(RegisterEntry entry)
    {
        var enrolment = entry.Member.Enrolment;
        List<string> parts = [];
        if (entry.TransferredIn)
        {
            parts.Add(entry.FirstAttendance is { } first ? $"T/I, first attendance {first.InWords()}" : "T/I");
        }

        if (enrolment.Status is EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped)
        {
            var how = enrolment.Status == EnrolmentStatus.TransferredOut ? "T/O" : "No longer in school";
            parts.Add(enrolment.LeftOn is { } last ? $"{how}, last day {last.InWords()}" : how);
        }

        return parts.Count == 0 ? null : string.Join(". ", parts);
    }

    public static int AgeOn(DateOnly birth, DateOnly on) => on.Year - birth.Year - (birth.AddYears(on.Year - birth.Year) > on ? 1 : 0);

    private static bool Is(EntryReader guardian, string relationship) => string.Equals(guardian.Text("Relationship")?.Trim(), relationship, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<FormNote> Notes(IReadOnlyList<RegisterEntry> listed, IReadOnlyList<MonthStay> stays, YearDays year)
    {
        yield return new("boys", $"The age is the one on {year.AgeOn.InWords()}, in whole years.");
        yield return new("boys", "Father and guardian are the parents and guardians on record by their relationship. The contact number is the first one on record.");
        if (listed.Any(e => e.Learner.Text("Address") is not null))
        {
            yield return new("boys", OneLine);
        }

        if (listed.Any(e => e.TransferredIn || e.Member.Enrolment.Status == EnrolmentStatus.TransferredOut))
        {
            yield return new("boys", "For a learner who came from or went to another school the form asks for the name of that school. An enrolment does not hold it, so write it by hand.");
        }

        if (stays.Any(s => s.ToAnother))
        {
            yield return new("boys", "A learner who moved to another section is on the register of that section only.");
        }
    }

    private static IEnumerable<FormNote> WhyBlank(YearDays year)
    {
        const string noDay = "The school year has no such day yet. Enter it in School set-up, under Years and terms.";
        const string notYet = "The day has not come yet, so nobody is counted.";
        const string noSemester = "The school keeps terms, and semesters are not kept here.";
        return
        [
            SectionRoll.NoAdviser,
            .. SectionRoll.Each("lrn", SectionRoll.NoLrn),
            .. SectionRoll.Each("motherTongue", "It is not on record for these learners, or you may not see it."),
            .. SectionRoll.Each("mother", "The mother's maiden name is not on record for these learners, or you may not see it."),
            .. SectionRoll.Each("father", "No father is on record for these learners. He is found by the relationship, written as Father."),
            .. SectionRoll.Each("guardian", "No guardian other than a parent is on record for these learners."),
            .. SectionRoll.Each("contactNumber", "No phone number is on record for these learners, or you may not see it."),
            .. SectionRoll.Each("address", $"There is no address on record, or you may not see it. {OneLine}"),
            .. new[] { "ethnicGroup", "religion", "learningModality" }.SelectMany(c => SectionRoll.Each(c, NotKept)),
            .. SectionRoll.Each("remarks", "There is nothing to remark about these learners."),
            new("registered.schoolYearBegins", year.StartsOn is null ? noDay : notYet),
            new("registered.schoolYearEnds", year.EndsOn is null ? noDay : notYet),
            new("schoolYearBegins", noDay), new("schoolYearEnds", noDay),
            .. new[] { "semester", "semesterBegins", "semesterEnds", "registered.semesterBegins", "registered.semesterEnds" }.Select(p => new FormNote(p, noSemester)),
            new("trackStrand", "The track, strand and course are not kept here."), new("course", "The track, strand and course are not kept here."),
        ];
    }
}
