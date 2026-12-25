using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Rules;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Ledger;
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
        if (lrn is not null && !Lrn.HasValidFormat(lrn))
        {
            throw read.Unreadable("Lrn", "is not 12 digits");
        }

        return new Learner(
            entry.Id.ToString(),
            lrn,
            ToName(read.RequiredText("LastName"))!,
            ToName(read.RequiredText("FirstName"))!,
            ToName(read.Text("MiddleName")),
            ToName(read.Text("NameExtension")),
            read.RequiredChoice("Sex", Choices.Sexes),
            read.RequiredDate("BirthDate"));
    }

    /// <summary>
    /// A name as it is shown. One stored before names were cleaned is cleaned here, and one that cannot be
    /// is shown as it is, because leaving a child's name out would be worse.
    /// </summary>
    public static string? ToName(string? stored) => PersonNames.Clean(stored).Value ?? stored;

    /// <summary>Text that groups entries, without the spaces nobody sees that would make two groups of one.</summary>
    public static string OneLine(string typed) => string.Join(' ', typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <param name="entry">The section.</param>
    /// <param name="schoolYear">The school year entry the section points at.</param>
    public static Section ToSection(Content entry, Content schoolYear)
    {
        var read = new EntryReader(entry, SchoolTypes.Section);
        RefuseOther(read, "SchoolYear", schoolYear);
        return new Section(
            entry.Id.ToString(), read.RequiredText("Name"), read.RequiredGradeLevel("GradeLevel"), ToSchoolYear(schoolYear), ToName(read.Text("AdviserName")))
        {
            TrackStrand = read.Text("TrackStrand") is { } track ? OneLine(track) : null,
        };
    }

    /// <param name="entry">The enrolment.</param>
    /// <param name="schoolYear">The school year entry the enrolment points at.</param>
    public static Enrolment ToEnrolment(Content entry, Content schoolYear) =>
        ToEnrolment(new EntryReader(entry, SchoolTypes.Enrolment), entry.LifecycleState, schoolYear);

    internal static Enrolment ToEnrolment(EntryReader read, string? state, Content schoolYear)
    {
        RefuseOther(read, "SchoolYear", schoolYear);
        return new Enrolment(
            read.EntryId.ToString(),
            read.RequiredReference("Learner").ToString(),
            ToSchoolYear(schoolYear),
            read.RequiredGradeLevel("GradeLevel"),
            read.Reference("Section")?.ToString(),
            ToStatus(read, state),
            read.Date("EnrolledOn"),
            read.Date("LeftOn"));
    }

    /// <param name="schoolYear">The school year entry.</param>
    /// <param name="requirements">Every document requirement of that year.</param>
    public static EnrolmentPolicy ToPolicy(Content schoolYear, IEnumerable<Content> requirements) => new(
        ToSchoolYear(schoolYear),
        [.. requirements.Select(ToRequirement)],
        new AgeCutOff(new EntryReader(schoolYear, SchoolTypes.SchoolYear).RequiredDate("AgeCutOff"), SetBySchool))
    {
        Dates = ToDates(new EntryReader(schoolYear, SchoolTypes.SchoolYear)),
    };

    /// <summary>When a withdrawn subsidy falls due on the family, or null while the school has not decided.</summary>
    public static RestoredSubsidyPolicy? ToRestoredSubsidy(Content schoolYear) =>
        ToRestoredSubsidy(new EntryReader(schoolYear, SchoolTypes.SchoolYear));

    internal static RestoredSubsidyPolicy? ToRestoredSubsidy(EntryReader schoolYear) =>
        (schoolYear.Int("WithdrawnSubsidyDueDays"), schoolYear.Date("WithdrawnSubsidyDueOn")) switch
        {
            (null, null) => null,
            (>= 0 and <= 366 and var days, null) => RestoredSubsidyPolicy.DaysAfter(days),
            (null, { } on) => RestoredSubsidyPolicy.OnDate(on),
            (_, null) => throw schoolYear.Unreadable("WithdrawnSubsidyDueDays", "is not from 0 to 366 days"),
            _ => throw schoolYear.Unreadable("WithdrawnSubsidyDueOn", "is set together with 'WithdrawnSubsidyDueDays', and only one of them can be"),
        };

    internal static HealthRecord ToHealthRecord(Content entry)
    {
        var read = new EntryReader(entry, SchoolTypes.HealthRecord);
        return new HealthRecord(
            entry.Id, read.RequiredReference("Enrolment"), read.RequiredDate("MeasuredOn"), read.RequiredDecimal("WeightKg"),
            read.RequiredDecimal("HeightCm"), read.Text("Remarks"));
    }

    /// <summary>The dates an entry of the year may carry. What the school did not set is our assumption.</summary>
    internal static PostingWindow ToPostingWindow(EntryReader schoolYear) =>
        PostingWindow.For(new SchoolYear(schoolYear.RequiredInt("StartYear")), schoolYear.Date("PostFrom"), schoolYear.Date("PostUntil"));

    /// <summary>One date without the other says nothing about the year, so both or none count.</summary>
    internal static SchoolYearDates? ToDates(EntryReader schoolYear) =>
        (schoolYear.Date("EnrolmentOpensOn"), schoolYear.Date("EndsOn")) is ({ } opens, { } last) ? new SchoolYearDates(opens, last, SetBySchool) : null;

    /// <summary>The first and last day of a year. Without dates of the school it is any day classes could be held, which is our reading.</summary>
    internal static (DateOnly First, DateOnly Last) ToSpan(EntryReader schoolYear) =>
        (schoolYear.Date("EnrolmentOpensOn") ?? new DateOnly(schoolYear.RequiredInt("StartYear"), 1, 1),
            schoolYear.Date("EndsOn") ?? new DateOnly(schoolYear.RequiredInt("StartYear") + 1, 7, 31));

    /// <summary>
    /// The last day on which the year is still being settled, with the remedial class after it. Our reading: the last
    /// day of August, when the next school year has begun at the latest.
    /// </summary>
    internal static DateOnly ToSettledBy(EntryReader schoolYear) => new(schoolYear.RequiredInt("StartYear") + 1, 8, 31);

    /// <summary>A waived document counts as received: a person decided the school does not need it.</summary>
    /// <param name="documents">The learner's documents.</param>
    /// <param name="schoolYear">The year they are asked for. A paper of another year does not count.</param>
    public static IReadOnlyCollection<string> ToDocumentsReceived(IEnumerable<Content> documents, Guid schoolYear) =>
    [
        .. documents
            .Select(d => new EntryReader(d, SchoolTypes.LearnerDocument))
            .Where(d => d.RequiredText("Status") is "received" or "waived")
            .Where(d => d.Reference("SchoolYear") is not { } year || year == schoolYear)
            .Select(d => d.RequiredText("Kind")),
    ];

    /// <param name="entry">The ledger entry.</param>
    /// <param name="enrolment">The enrolment it points at, which says whose account and which year.</param>
    public static LedgerEntry ToLedgerEntry(Content entry, Enrolment enrolment) =>
        ToLedgerEntry(new EntryReader(entry, SchoolTypes.LedgerEntry), enrolment, entry.Id.ToString());

    internal static LedgerEntry ToLedgerEntry(EntryReader read, Enrolment enrolment, string id)
    {
        if (read.RequiredReference("Enrolment").ToString() != enrolment.Id)
        {
            throw read.Unreadable("Enrolment", "points at another entry than the one it was read with");
        }

        return new LedgerEntry(
            id,
            enrolment.LearnerId,
            enrolment.SchoolYear,
            read.RequiredDate("EntryDate"),
            // A payment with no receipt number of its own goes by the number the system gave it.
            read.Text("ReferenceNumber") ?? read.Text("Number") ?? string.Empty,
            read.RequiredChoice("Kind", Choices.LedgerKinds),
            read.RequiredPesos("Amount"),
            read.Text("Description") ?? string.Empty)
        {
            SubsidyCode = read.Text("Program"),
            VoidsEntryId = read.Reference("Voids")?.ToString(),
            Reason = read.Text("Reason"),
        };
    }

    private static readonly RuleSource SetBySchool = new("Set by the school for the year", null, null, RuleStatus.SchoolPolicy);

    private static DocumentRequirement ToRequirement(Content entry)
    {
        var read = new EntryReader(entry, SchoolTypes.DocumentRequirement);
        var from = read.Int("FromGrade") ?? 0;
        var to = read.Int("ToGrade") ?? 12;
        if (from < 0 || to > 12 || from > to)
        {
            throw read.Unreadable("ToGrade", "is not a grade level from FromGrade to 12");
        }

        return new DocumentRequirement(
            read.RequiredText("Code"),
            read.RequiredText("Name"),
            read.RequiredChoice("NeededFor", Choices.DocumentSteps),
            read.RequiredYesNo("Blocks"),
            [.. Enumerable.Range(from, to - from + 1).Select(g => new GradeLevel(g))],
            read.Choice("Origin", Choices.Origins) is { } origin ? [origin] : [],
            SetBySchool);
    }

    // Core reads an entry with no stored state as being in the type's initial state.
    private static EnrolmentStatus ToStatus(EntryReader read, string? state) => state switch
    {
        null => EnrolmentStatus.Applied,
        _ when Enum.GetNames<EnrolmentStatus>().Contains(state) => Enum.Parse<EnrolmentStatus>(state),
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
