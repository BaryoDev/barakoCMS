using barakoCMS.Models;
using PhSchool.Module.Features.Ledger;
using PhSchool.Module.Guards;
using PhSchool.Module.Hooks;
using PhSchool.Module.Mapping;
using PhSchool.Module.Roles;
using PhSchool.Module.Vouchers;
using PhSchool.Rules.Model;
using static PhSchool.Module.ContentTypes.FieldShapes;

namespace PhSchool.Module.ContentTypes;

/// <summary>Every content type a school needs, in an order where a type comes after the ones it points at.</summary>
/// <remarks>
/// None is publicly deliverable and none is event sourced. <c>SchoolRecordGuard</c> refuses a later
/// change that would make one so.
/// </remarks>
public static class SchoolTypeDefinitions
{
    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<string>>> FieldNamesByType = new(() =>
        All().ToDictionary(
            t => t.Name,
            t => (IReadOnlyList<string>)[.. t.Fields.Select(f => f.Name)],
            StringComparer.OrdinalIgnoreCase));

    /// <remarks>A rule in <see cref="CheckedHere"/> is not on its type, so that core does not check it as well.</remarks>
    public static IReadOnlyList<ContentTypeDefinition> All()
    {
        var types = Declared();
        foreach (var type in types.Where(GrowsWithLearners))
        {
            type.Uniqueness = null;
        }

        return types;
    }

    /// <summary>The rules of one entry for each value that <c>UniqueEntries</c> checks, by type.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<UniquenessRule>> CheckedHere { get; } =
        Declared().Where(t => GrowsWithLearners(t) && t.Uniqueness is not null).ToDictionary(t => t.Name, t => (IReadOnlyList<UniquenessRule>)t.Uniqueness!);

    /// <summary>The state an entry without one is in, or null for a type that has no steps.</summary>
    internal static string? InitialState(string contentType) => InitialStates.GetValueOrDefault(contentType);

    private static readonly Dictionary<string, string> InitialStates =
        Declared().Where(t => t.Lifecycle is not null).ToDictionary(t => t.Name, t => t.Lifecycle!.InitialState);

    // Core reads every entry of a type to check its rules, which only a short list can bear.
    private static bool GrowsWithLearners(ContentTypeDefinition type) => type.Fields.Exists(f => f.Name is "Enrolment" or "Learner" or "Class");

    private static IReadOnlyList<ContentTypeDefinition> Declared() =>
    [
        Profile(), SchoolYear(), Term(), Section(), Subject(), Class(),
        DocumentRequirement(), Learner(), Guardian(), LearnerDocument(), Enrolment(),
        AttendanceDay(), HealthRecord(),
        FeeScheduleLine(), PaymentPlan(), PaymentPlanDate(), Instalment(),
        VoucherProgramme(), ProgrammeTerm(), SlotAllotment(), SubsidyGrant(), BillingStatement(), BillingLine(),
        BillingSummaryLine(), TransferRecord(),
        LedgerEntry(), TuitionIncrease(), TuitionIncreaseUse(),
        .. GradeTypeDefinitions.All(),
    ];

    /// <summary>The fields that hold a person's name, by type. They are cleaned before they are stored.</summary>
    internal static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> NamesOfPeople = new Dictionary<string, IReadOnlyList<string>>
    {
        [SchoolTypes.Profile] = ["SchoolHead"],
        [SchoolTypes.Section] = ["AdviserName"],
        [SchoolTypes.Class] = ["TeacherName"],
        [SchoolTypes.Learner] = ["LastName", "FirstName", "MiddleName", "NameExtension", "MothersMaidenName"],
        [SchoolTypes.Guardian] = ["Name"],
    };

    /// <summary>The fields the forms group by. They are stored without spaces at the ends and with one between words.</summary>
    internal static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> GroupedBy = new Dictionary<string, IReadOnlyList<string>>
    {
        [SchoolTypes.Section] = ["TrackStrand"],
    };

    /// <summary>The fields this module declares on a type, or null for a type that is not one of these.</summary>
    internal static IReadOnlyList<string>? FieldNames(string contentType) => FieldNamesByType.Value.GetValueOrDefault(contentType);

    /// <summary>A field an earlier version required, which entries of this version cannot always have.</summary>
    internal static bool NoLongerRequired(string contentType, string field) => (contentType, field) is (SchoolTypes.OutsideGrade, "Grade");

    /// <summary>The names of the types, in the order they are made.</summary>
    internal static IReadOnlyList<string> Names { get; } = [.. All().Select(t => t.Name)];

    /// <summary>The spelling a type is stored under, or null for a type that is not one of these.</summary>
    internal static string? CanonicalName(string contentType) =>
        FieldNamesByType.Value.Keys.FirstOrDefault(n => string.Equals(n, contentType, StringComparison.OrdinalIgnoreCase));

    private static ContentTypeDefinition Profile()
    {
        var type = Type(SchoolTypes.Profile, "School profile", "The school this installation keeps records for.",
            Text("Name").Required(), Text("SchoolId", 20), Text("Region"), Text("Division"), Text("District"), Text("Address", 500), Text("SchoolHead"));
        type.IsSingleton = true;
        return type;
    }

    private static ContentTypeDefinition SchoolYear() => Type(
        SchoolTypes.SchoolYear, "School year", "Named by the calendar year it starts in.",
        [OneEach("OneEntryPerYear", "StartYear")],
        Whole("StartYear", 1900, 2200).Required(), Date("StartsOn"), Date("EndsOn"), Date("AgeCutOff").Required(),
        Date("EnrolmentOpensOn"),
        // When a family pays what a withdrawn subsidy puts back on it. The school decides, one way or the
        // other, for each year, so a new answer never moves the due dates of an old statement.
        Whole("WithdrawnSubsidyDueDays", 0, 366), Date("WithdrawnSubsidyDueOn"),
        // The dates a ledger entry of the year may carry. Left out, PostingWindow gives them.
        Date("PostFrom"), Date("PostUntil"));

    private static ContentTypeDefinition Term() => Type(
        SchoolTypes.Term, "Term", "One term of a school year. How many there are is the number of entries.",
        [OneEach("OneTermPerNumber", "SchoolYear", "Number")],
        Reference("SchoolYear", SchoolTypes.SchoolYear).Required(), Whole("Number", 1, 12).Required(),
        Text("Name").Required(), Date("StartsOn").Required(), Date("EndsOn").Required(),
        // Attendance is told on a report card only when every class day has a mark.
        Whole("ClassDays", 1, 366));

    private static ContentTypeDefinition Section() => Type(
        SchoolTypes.Section, "Section", "A group of learners in one grade level for one school year.",
        [OneEach("OneSectionPerName", "SchoolYear", "GradeLevel", "Name")],
        Text("Name").Required(), Whole("GradeLevel", 0, 12).Required(),
        Reference("SchoolYear", SchoolTypes.SchoolYear).Required(), UserId("Adviser"), Text("AdviserName"),
        Whole("Capacity", 1, 500),
        // Senior high: printed over every form of the section.
        Text("TrackStrand", 100));

    private static ContentTypeDefinition Subject() => Type(
        SchoolTypes.Subject, "Subject", "A learning area the school teaches.",
        [OneEach("OneSubjectPerCode", "Code")],
        Text("Code", 40).Required(), Text("Name").Required());

    private static ContentTypeDefinition Class() => Type(
        SchoolTypes.Class, "Class", "One subject taught to one section by one teacher.",
        [OneEach("OneClassPerSubjectAndSection", "Subject", "Section")],
        Reference("Subject", SchoolTypes.Subject).Required(), Reference("Section", SchoolTypes.Section).Required(),
        UserId("Teacher").Required(), Text("TeacherName"),
        // Only where the name of the subject does not say it, as for most senior high subjects.
        Choice("WeightGroup", Choices.WeightGroups.Keys),
        // Senior high: the general average is weighted by units.
        Number("Units", 0.01m, 100m),
        // The learning area this subject is one part of, such as MAPEH for Music.
        Reference("PartOf", SchoolTypes.Subject),
        // Numbers of the terms it is taught in, such as 1,2. Left out, it is every term.
        Text("TermsTaught", 20, "^[1-9](,[1-9])*$"),
        // Whoever made it was told that it takes the general averages of the section away until it is graded.
        YesNo(ClassHook.Accept));

    private static ContentTypeDefinition Learner() => Type(
        SchoolTypes.Learner, "Learner", "A child the school keeps records for.",
        Text("Lrn", 12, "^[0-9]{12}$").OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal, SchoolRoles.Auditor),
        Text("LastName").Required(), Text("FirstName").Required(), Text("MiddleName"), Text("NameExtension", 20),
        Choice("Sex", Choices.Sexes.Keys).Required(),
        Date("BirthDate").Required().OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal),
        Text("Address", 500).OnlyFor(SchoolRoles.Registrar),
        Text("HealthNotes", 2000).OnlyFor(SchoolRoles.Registrar),
        // The LIS asks for both, and no form of the school needs them, so both are optional.
        Text("MothersMaidenName").OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal),
        Text("MotherTongue", 100).OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal),
        // A twin or a namesake somebody compared with this child. The voucher check asks no more once all three are there.
        Reference("NotTheSameAs", SchoolTypes.Learner).OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal, SchoolRoles.Auditor),
        Text("ComparedBy").OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal, SchoolRoles.Auditor),
        Date("ComparedOn").OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal, SchoolRoles.Auditor));

    private static ContentTypeDefinition Guardian() => Type(
        SchoolTypes.Guardian, "Guardian", "A parent or guardian of one learner.",
        Reference("Learner", SchoolTypes.Learner).Required(), Text("Name").Required(), Text("Relationship", 60),
        Text("Phone", 60).OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal, SchoolRoles.Cashier),
        Text("Email").OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal, SchoolRoles.Cashier),
        Text("Address", 500).OnlyFor(SchoolRoles.Registrar));

    private static ContentTypeDefinition LearnerDocument() => Type(
        SchoolTypes.LearnerDocument, "Learner document", "One item of a learner's document checklist.",
        [OneEach(UniqueEntries.OnePaper, "Learner", "Kind", "SchoolYear")],
        Reference("Learner", SchoolTypes.Learner).Required(), Text("Kind", 60).Required(),
        // Left out for a paper that does not change, such as a birth certificate.
        Reference("SchoolYear", SchoolTypes.SchoolYear),
        Choice("Status", "pending", "received", "waived").Required(),
        // The day the paper came in, as whoever took it says. Left out, it is not known and never today.
        Date("ReceivedOn"), Text("Remarks", 500), Text(LearnerDocumentHook.Earlier, 2000));

    private static ContentTypeDefinition DocumentRequirement() => Type(
        SchoolTypes.DocumentRequirement, "Document requirement", "A paper the school asks for, and the step that waits for it.",
        [OneEach("OneRequirementPerCode", "SchoolYear", "Code")],
        Reference("SchoolYear", SchoolTypes.SchoolYear).Required(), Text("Code", 60).Required(), Text("Name").Required(),
        Choice("NeededFor", Choices.DocumentSteps.Keys).Required(), YesNo("Blocks").Required(),
        Whole("FromGrade", 0, 12), Whole("ToGrade", 0, 12), Choice("Origin", Choices.Origins.Keys));

    private static ContentTypeDefinition Enrolment()
    {
        // A learner who left can enrol again in the same year, so EnrolmentHook decides whether the
        // year is taken. This rule holds the part one state can say, whatever route a write takes.
        var oneEnrolled = OneEach("OneEnrolledPerYear", "Learner", "SchoolYear");
        oneEnrolled.WhenState = nameof(EnrolmentStatus.Enrolled);

        var type = Type(
            SchoolTypes.Enrolment, "Enrolment", "One learner in one school year.",
            [oneEnrolled],
            Reference("Learner", SchoolTypes.Learner).Required(), Reference("SchoolYear", SchoolTypes.SchoolYear).Required(),
            Whole("GradeLevel", 0, 12).Required(), Reference("Section", SchoolTypes.Section),
            Choice("Origin", Choices.Origins.Keys).Required(),
            Date("AssessedOn"), Date("EnrolledOn"), Date("CompletedOn"), Date("LeftOn"),
            Date(SectionMoves.Day), Text(SectionMoves.Before, 2000),
            Text("LeaveReason", 500).OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal),
            Text(EnrolmentMoves.UndoReason, 500).OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal),
            // The first day the learner was present, which the LIS asks for. It is not the day of enrolment.
            Date("FirstAttendance"));
        type.Lifecycle = new LifecycleDefinition
        {
            States = [.. Enum.GetNames<EnrolmentStatus>()],
            InitialState = nameof(EnrolmentStatus.Applied),
            Transitions = [.. EnrolmentMoves.All.Select(m => m.ToTransition()), EnrolmentMoves.ToUndoCompletion()],
        };
        return type;
    }

    private static ContentTypeDefinition AttendanceDay() => Type(
        SchoolTypes.AttendanceDay, "Attendance", "One learner on one school day.",
        [OneEach("OneMarkPerDay", "Enrolment", "Day")],
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Reference("Section", SchoolTypes.Section).Required(),
        // Text and not a date: a uniqueness rule cannot compare a date field.
        Text("Day", 10, DayPattern).Required(),
        Choice("Mark", "present", "absent", "late").Required(), Text("Remarks", 500)).Clearable();

    // No role reads it through the entry routes, so it is in no list, search or history. Its own endpoint
    // and SF8 read it.
    private static ContentTypeDefinition HealthRecord() => Type(
        SchoolTypes.HealthRecord, "Health record",
        "One weighing and measuring of one learner. This is sensitive personal data about a child: record it only for the school's health report, and show it only to the registrar and the health officer.",
        [],
        Reference("Enrolment", SchoolTypes.Enrolment).Required(),
        // Text and not a date, because the hook looks for another record of the same day.
        Text("MeasuredOn", 10, DayPattern).Required().OnlyFor(SchoolRoles.Registrar, SchoolRoles.HealthOfficer),
        // The bounds only catch a value typed in the wrong unit.
        Number("WeightKg", 1m, 300m).Required().OnlyFor(SchoolRoles.Registrar, SchoolRoles.HealthOfficer),
        Number("HeightCm", 30m, 250m).Required().OnlyFor(SchoolRoles.Registrar, SchoolRoles.HealthOfficer),
        Text("Remarks", 500).OnlyFor(SchoolRoles.Registrar, SchoolRoles.HealthOfficer));

    private static ContentTypeDefinition FeeScheduleLine() => Type(
        SchoolTypes.FeeScheduleLine, "Fee", "One fee of a grade level in a school year.",
        [OneEach("OneFeePerCode", "SchoolYear", "GradeLevel", "Code")],
        Reference("SchoolYear", SchoolTypes.SchoolYear).Required(), Whole("GradeLevel", 0, 12).Required(),
        Text("Code", 40).Required(), Text("Name").Required(), Pesos("Amount", 0m).Required(), Date("DueOn"),
        // A subsidy may cover tuition only, so a check has to know which fees are tuition.
        Choice("Category", "tuition", "other").Required());

    private static ContentTypeDefinition PaymentPlan() => Type(
        SchoolTypes.PaymentPlan, "Payment plan", "How the school splits a year's fees. Its due dates are separate entries.",
        [OneEach("OnePlanPerCode", "SchoolYear", "Code")],
        Reference("SchoolYear", SchoolTypes.SchoolYear).Required(), Text("Code", 40).Required(), Text("Name").Required(),
        Choice("Remainder", Choices.Remainders.Keys).Required(), Pesos("DownPayment", 0m), Date("DownPaymentOn"));

    private static ContentTypeDefinition PaymentPlanDate() => Type(
        SchoolTypes.PaymentPlanDate, "Payment plan due date", "One due date of a payment plan, after the down payment.",
        [OneEach("OneDatePerNumber", "Plan", "Number")],
        Reference("Plan", SchoolTypes.PaymentPlan).Required(), Whole("Number", 1, 60).Required(), Date("DueOn").Required());

    private static ContentTypeDefinition Instalment() => Type(
        SchoolTypes.Instalment, "Instalment", "What a family has agreed to pay by one date. Number 0 is the down payment.",
        [OneEach("OneInstalmentPerNumber", "Enrolment", "Number")],
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Whole("Number", 0, 60).Required(),
        Date("DueOn").Required(), Pesos("Amount", 0.01m).Required());

    private static ContentTypeDefinition VoucherProgramme() => Type(
        SchoolTypes.VoucherProgramme, "Voucher programme", "A government subsidy programme in one school year. Its rules are programme terms.",
        [OneEach("OneProgrammePerYear", "SchoolYear", "Code")],
        Reference("SchoolYear", SchoolTypes.SchoolYear).Required(), Text("Code", 60, "^[a-z0-9-]+$").Required(), Text("Name").Required());

    private static ContentTypeDefinition ProgrammeTerm() => Type(
        SchoolTypes.ProgrammeTerm, "Programme term", "One rule of a programme for its year, with the text it was read in.",
        Reference("Programme", SchoolTypes.VoucherProgramme).Required(), Choice("Term", ProgrammeTerms.Names).Required(),
        Whole("FromGrade", 0, 12), Whole("ToGrade", 0, 12), Whole("Instalment", 1, 12), Date("On"),
        Pesos("Amount", 0m), Whole("Count", 1, 9999), YesNo("Yes"), Text("Text"),
        Choice("SourceStatus", Choices.SourceStatuses.Keys).Required(), Text("SourceTitle").Required(),
        Text("SourceParagraph"), Text("SourceUrl", 500), Text("Note", 500));

    private static ContentTypeDefinition SlotAllotment() => Type(
        SchoolTypes.SlotAllotment, "Slot allotment", "How many grantees a programme allows. Without a grade it is for the whole programme.",
        [OneEach("OneAllotmentPerGrade", "Programme", "GradeLevel")],
        Reference("Programme", SchoolTypes.VoucherProgramme).Required(), Whole("GradeLevel", 0, 12), Whole("Slots", 0, 100000).Required());

    // Two grants of one programme are not refused: one that ended and its replacement are both true. The
    // voucher check reports two that are active.
    private static ContentTypeDefinition SubsidyGrant() => Type(
        SchoolTypes.SubsidyGrant, "Subsidy grant", "A voucher or other subsidy a learner holds for one enrolment.",
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Text("Program", 60).Required(),
        Text("CertificateNumber", 60), Pesos("Amount", 0m).Required(), Choice("Status", Choices.GrantStatuses.Keys).Required(),
        Date("AwardedOn"), Date("EndedOn"), Text("Remarks", 500));

    private static ContentTypeDefinition BillingStatement() => Type(
        SchoolTypes.BillingStatement, "Billing statement", "One bill to a programme. What it claims is its billing lines.",
        [OneEach("OneStatementPerNumber", "SchoolYear", "Number")],
        Reference("SchoolYear", SchoolTypes.SchoolYear).Required(), Text("Program", 60).Required(), Text("Number", 60).Required(),
        Whole("Instalment", 1, 12), Date("BilledOn"), Date("DocumentsCompleteOn"), Date("PaidOn"), Text("Remarks", 500));

    // As billed, so a wrong LRN or a learner billed twice can be recorded and then found.
    private static ContentTypeDefinition BillingLine() => Type(
        SchoolTypes.BillingLine, "Billing line", "One learner on one bill, with the LRN, certificate and grade as they were billed.",
        Reference("Statement", SchoolTypes.BillingStatement).Required(), Reference("Learner", SchoolTypes.Learner).Required(),
        Text("Lrn", 40).OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal, SchoolRoles.Auditor),
        Text("CertificateNumber", 60), Whole("GradeLevel", 0, 12).Required(), Pesos("Amount", 0m).Required(),
        Choice("Status", Choices.BillingStatuses.Keys).Required(),
        Pesos("ReceivedAmount", 0m), Date("ReceivedOn"), Text("Remarks", 500), Text(BillingLineHook.Why, 500), Text(BillingLineHook.Earlier, BillingLineHook.LongestHistory));

    private static ContentTypeDefinition BillingSummaryLine() => Type(
        SchoolTypes.BillingSummaryLine, "Billing summary line", "What the summary sent with a bill says for one grade level.",
        [OneEach("OneLinePerGrade", "Statement", "GradeLevel")],
        Reference("Statement", SchoolTypes.BillingStatement).Required(), Whole("GradeLevel", 0, 12).Required(),
        Whole("Learners", 0, 100000).Required(), Pesos("Total", 0m).Required());

    private static ContentTypeDefinition TransferRecord() => Type(
        SchoolTypes.TransferRecord, "Transfer record", "What another school says about a learner who came from there.",
        Reference("Learner", SchoolTypes.Learner).Required(),
        // It appears in findings, so it is the school's id and never a name or a remark.
        Text("OtherSchoolId", 20, "^[0-9A-Za-z-]+$").Required(),
        Whole("LastSchoolYear", 1900, 2200).Required(), Whole("GradeLevel", 0, 12).Required(), Text("Program", 60),
        // Left out when the record does not say. The check then asks for the answer.
        YesNo("BilledThere"), Date("ReceivedOn"), Text("Remarks", 500));

    // Only the year is required. What is missing is reported, and nothing waits for it.
    private static ContentTypeDefinition TuitionIncrease() => Type(
        SchoolTypes.TuitionIncrease, "Tuition increase", "The consultation held for a tuition increase, and how much the increase brought in.",
        [OneEach("OneIncreasePerYear", "SchoolYear")],
        Reference("SchoolYear", SchoolTypes.SchoolYear).Required(), Date("ConsultedOn"), Text("WhoWasTold", 1000), Text("Evidence", 1000),
        Pesos("AmountBroughtIn", 0m), Text("Remarks", 1000));

    private static ContentTypeDefinition TuitionIncreaseUse() => Type(
        SchoolTypes.TuitionIncreaseUse, "Use of a tuition increase", "One thing the money of a tuition increase was spent on.",
        Reference("Increase", SchoolTypes.TuitionIncrease).Required(), Choice("Use", Choices.IncreaseUses.Keys).Required(),
        Pesos("Amount", 0.01m).Required(), Date("SpentOn"), Text("Description", 500).Required(), Text("Evidence", 1000));

    private static ContentTypeDefinition LedgerEntry()
    {
        var type = Type(
            SchoolTypes.LedgerEntry, "Ledger entry", "One posted line of an enrolment's account. Never edited: a mistake is voided.",
            [OneEach("OneVoidPerEntry", "Voids"), OneEach("OneEntryPerPlace", "Enrolment", "Sequence")],
            Reference("Enrolment", SchoolTypes.Enrolment).Required(),
            Choice("Kind", Choices.LedgerKinds.Keys).Required(),
            Pesos("Amount", 0.01m).Required(), Date("EntryDate").Required(), Text("Description", 500),
            Text("Number", 40), Whole("Sequence", 1, int.MaxValue), Text("Method", 40), Text("ReferenceNumber", 120), Text("Program", 60),
            Reference("Fee", SchoolTypes.FeeScheduleLine), Reference("Grant", SchoolTypes.SubsidyGrant),
            Reference("Voids", SchoolTypes.LedgerEntry), Text("Reason", 500),
            // The person at the counter said one receipt covers this payment as well.
            YesNo(ReceiptNumbers.Accept),
            // Which request posted it, so a lost answer can be asked for. Written by LedgerPosting.
            Text(RequestMarks.Field, 64));

        // One state and no way out of it, so core refuses a status change as well.
        type.Lifecycle = new LifecycleDefinition { States = ["Posted"], InitialState = "Posted" };
        return type;
    }

    /// <summary>What a cleared entry says about it. The hook writes who and when.</summary>
    internal static ContentTypeDefinition Clearable(this ContentTypeDefinition type)
    {
        type.Fields.AddRange([YesNo(Clearing.Flag), Text(Clearing.Reason, 500), UserId(Clearing.By), Text(Clearing.At, 40)]);
        return type;
    }

    internal static ContentTypeDefinition Type(string name, string display, string description, params FieldDefinition[] fields) =>
        Type(name, display, description, [], fields);

    internal static ContentTypeDefinition Type(
        string name, string display, string description, List<UniquenessRule> uniqueness, params FieldDefinition[] fields) => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            DisplayName = display,
            Description = description,
            Fields = [.. fields],
            Uniqueness = uniqueness.Count == 0 ? null : uniqueness,
        };
}
