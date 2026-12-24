using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Mapping;

/// <summary>
/// Entries to the records <c>PhSchool.Rules</c> works on. Anything that loads entries for a rule goes
/// through here, so there is one place that says what a stored entry means.
/// </summary>
public static class SchoolMapper
{
    public static School ToSchool(Content entry)
    {
        var read = new EntryReader(entry, SchoolTypes.Profile);
        return new School(entry.Id.ToString(), read.RequiredText("Name"), read.Text("Region"), read.Text("Division"), read.Text("District"));
    }

    public static SchoolYear ToSchoolYear(Content entry) =>
        new(new EntryReader(entry, SchoolTypes.SchoolYear).RequiredInt("StartYear"));

    public static Learner ToLearner(Content entry)
    {
        var read = new EntryReader(entry, SchoolTypes.Learner);
        var lrn = read.Text("Lrn");
        if (lrn is not null && !IsLrn(lrn))
        {
            throw read.Unreadable("Lrn", "is not 12 digits");
        }

        return new Learner(
            entry.Id.ToString(),
            lrn,
            read.RequiredText("LastName"),
            read.RequiredText("FirstName"),
            read.Text("MiddleName"),
            read.Text("NameExtension"),
            read.RequiredOneOf("Sex", ["male", "female"]) == "male" ? Sex.Male : Sex.Female,
            read.RequiredDate("BirthDate"));
    }

    /// <param name="entry">The section.</param>
    /// <param name="schoolYear">The school year entry the section points at.</param>
    public static Section ToSection(Content entry, Content schoolYear)
    {
        var read = new EntryReader(entry, SchoolTypes.Section);
        RefuseOther(read, "SchoolYear", schoolYear);
        return new Section(
            entry.Id.ToString(), read.RequiredText("Name"), read.RequiredGradeLevel("GradeLevel"), ToSchoolYear(schoolYear), read.Text("AdviserName"));
    }

    /// <param name="entry">The enrolment.</param>
    /// <param name="schoolYear">The school year entry the enrolment points at.</param>
    public static Enrolment ToEnrolment(Content entry, Content schoolYear)
    {
        var read = new EntryReader(entry, SchoolTypes.Enrolment);
        RefuseOther(read, "SchoolYear", schoolYear);
        return new Enrolment(
            entry.Id.ToString(),
            read.RequiredReference("Learner").ToString(),
            ToSchoolYear(schoolYear),
            read.RequiredGradeLevel("GradeLevel"),
            read.Reference("Section")?.ToString(),
            ToStatus(entry, read),
            read.Date("EnrolledOn"),
            read.Date("LeftOn"));
    }

    internal static bool IsLrn(string text) => text.Length == 12 && text.All(char.IsAsciiDigit);

    // Core reads an entry with no stored state as being in the type's initial state.
    private static EnrolmentStatus ToStatus(Content entry, EntryReader read) => entry.LifecycleState switch
    {
        null => EnrolmentStatus.Applied,
        { } state when Enum.GetNames<EnrolmentStatus>().Contains(state) => Enum.Parse<EnrolmentStatus>(state),
        _ => throw read.Unreadable("LifecycleState", "is not an enrolment status"),
    };

    private static void RefuseOther(EntryReader read, string field, Content target)
    {
        if (read.RequiredReference(field) != target.Id)
        {
            throw read.Unreadable(field, "points at another entry than the one it was read with");
        }
    }
}
