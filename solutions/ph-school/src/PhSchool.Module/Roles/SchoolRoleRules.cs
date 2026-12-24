using barakoCMS.Models;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Roles;

/// <summary>
/// What one role may do with one content type. The owner path is the field, on the entry or on the
/// entry it points at, that has to name the caller.
/// </summary>
internal sealed record TypeAccess(string ContentType, bool Read, bool Create, bool Update, string? OwnerPath = null)
{
    /// <summary>Status steps the role may take without being able to change the entry otherwise.</summary>
    public IReadOnlyList<string> Steps { get; init; } = [];

    public static TypeAccess Reads(string type, string? ownerPath = null) => new(type, true, false, false, ownerPath);

    public static TypeAccess Writes(string type, string? ownerPath = null) => new(type, true, true, true, ownerPath);

    /// <summary>Changes what is there and makes nothing new.</summary>
    public static TypeAccess Updates(string type) => new(type, true, false, true);

    public static TypeAccess Posts(string type, string? ownerPath = null) => new(type, true, true, false, ownerPath);

    /// <summary>Writes, and finds nothing of it by the entry routes: no list, no search, no history.</summary>
    public static TypeAccess WritesUnseen(string type) => new(type, false, true, true);

    /// <summary>Adds, and neither changes nor finds any of it by the entry routes.</summary>
    public static TypeAccess PostsUnseen(string type) => new(type, false, true, false);
}

internal sealed record RoleDefaults(SeededRole Role, string Description, IReadOnlyList<string> Capabilities, IReadOnlyList<TypeAccess> Access);

/// <summary>
/// Who may do what. No role may delete, and nobody but the registrar writes an enrolment. A teacher reads the
/// learners of their own classes and section through the module's lists and the search, which know whose they are.
/// </summary>
internal static class SchoolRoleRules
{
    private static readonly TypeAccess[] SetupReads =
    [
        TypeAccess.Reads(SchoolTypes.Profile), TypeAccess.Reads(SchoolTypes.SchoolYear), TypeAccess.Reads(SchoolTypes.Term),
        TypeAccess.Reads(SchoolTypes.Section), TypeAccess.Reads(SchoolTypes.Subject), TypeAccess.Reads(SchoolTypes.DocumentRequirement),
    ];

    private static readonly TypeAccess[] SetupWrites =
    [
        TypeAccess.Writes(SchoolTypes.SchoolYear), TypeAccess.Writes(SchoolTypes.Term), TypeAccess.Writes(SchoolTypes.Section),
        TypeAccess.Writes(SchoolTypes.Subject), TypeAccess.Writes(SchoolTypes.Class), TypeAccess.Writes(SchoolTypes.DocumentRequirement),
        TypeAccess.Writes(SchoolTypes.VoucherProgramme), TypeAccess.Writes(SchoolTypes.ProgrammeTerm), TypeAccess.Writes(SchoolTypes.SlotAllotment),
    ];

    private static readonly TypeAccess[] VoucherReads =
    [
        TypeAccess.Reads(SchoolTypes.VoucherProgramme), TypeAccess.Reads(SchoolTypes.ProgrammeTerm), TypeAccess.Reads(SchoolTypes.SlotAllotment),
    ];

    private static readonly TypeAccess[] PlanReads = [TypeAccess.Reads(SchoolTypes.PaymentPlan), TypeAccess.Reads(SchoolTypes.PaymentPlanDate)];

    private static readonly TypeAccess[] IncreaseReads = [TypeAccess.Reads(SchoolTypes.TuitionIncrease), TypeAccess.Reads(SchoolTypes.TuitionIncreaseUse)];

    private static readonly TypeAccess[] BillingDetailReads = [TypeAccess.Reads(SchoolTypes.BillingSummaryLine), TypeAccess.Reads(SchoolTypes.TransferRecord)];

    private static readonly TypeAccess[] PolicyReads = [TypeAccess.Reads(SchoolTypes.GradingPolicy), TypeAccess.Reads(SchoolTypes.ApprovedWeights)];

    private static readonly TypeAccess[] ClassRecordReads =
    [
        TypeAccess.Reads(SchoolTypes.ClassRecordItem), TypeAccess.Reads(SchoolTypes.Score), TypeAccess.Reads(SchoolTypes.LearningRating),
        TypeAccess.Reads(SchoolTypes.YearEndRating),
    ];

    /// <summary>What a role could read all of in an earlier version and cannot in this one.</summary>
    public static readonly IReadOnlySet<(Guid Role, string ContentType)> OpenReadWithdrawn = new HashSet<(Guid, string)>
    {
        (SchoolRoles.Teacher.Id, SchoolTypes.Learner), (SchoolRoles.Teacher.Id, SchoolTypes.Enrolment),
    };

    public static readonly IReadOnlyList<RoleDefaults> All =
    [
        new(SchoolRoles.Registrar, "Keeps learners, guardians, sections and enrolment.",
            [SchoolCapabilities.TakeEnrolmentStep, SchoolCapabilities.ReadLearnerRecord, SchoolCapabilities.ReadClassList, SchoolCapabilities.CheckVouchers,
                SchoolCapabilities.FillOfficialForms, SchoolCapabilities.ReadHealthRecords, SchoolCapabilities.ReadGrades, SchoolCapabilities.ReadAllGrades,
                SchoolCapabilities.LockTerm, SchoolCapabilities.LockAnyTerm, SchoolCapabilities.ReadStaffList, SchoolCapabilities.SearchLearners,
                SchoolCapabilities.FindAnyLearner, SchoolCapabilities.ReadAnySectionList, SchoolCapabilities.UndoCompletion,
                SchoolCapabilities.IssueReportCards, SchoolCapabilities.ReadIssuedReportCards, SchoolCapabilities.ReadAwards],
            [
                TypeAccess.Reads(SchoolTypes.Profile), .. SetupWrites, TypeAccess.WritesUnseen(SchoolTypes.HealthRecord),
                TypeAccess.Writes(SchoolTypes.Learner), TypeAccess.Writes(SchoolTypes.Guardian),
                TypeAccess.Writes(SchoolTypes.LearnerDocument), TypeAccess.Writes(SchoolTypes.Enrolment),
                TypeAccess.Writes(SchoolTypes.SubsidyGrant), TypeAccess.Writes(SchoolTypes.BillingStatement), TypeAccess.Writes(SchoolTypes.BillingLine),
                TypeAccess.Writes(SchoolTypes.BillingSummaryLine), TypeAccess.Writes(SchoolTypes.TransferRecord),
                .. PolicyReads, .. ClassRecordReads, TypeAccess.Reads(SchoolTypes.ScoreExcuse), TypeAccess.Writes(SchoolTypes.OutsideGrade),
                TypeAccess.Posts(SchoolTypes.TermLock), TypeAccess.Reads(SchoolTypes.TermReopening), TypeAccess.Reads(SchoolTypes.MovedTermDecision),
                TypeAccess.Reads(SchoolTypes.HeadDecision), TypeAccess.Writes(SchoolTypes.RemedialMark), TypeAccess.Reads(SchoolTypes.AwardClearance),
                TypeAccess.PostsUnseen(SchoolTypes.ReportCardIssue),
                TypeAccess.Reads(SchoolTypes.AttendanceDay), TypeAccess.Reads(SchoolTypes.FeeScheduleLine),
            ]),
        new(SchoolRoles.Cashier, "Posts charges and payments. Sees no grades.",
            [SchoolCapabilities.PostToLedger, SchoolCapabilities.ReadStatement, SchoolCapabilities.AssessGradeLevel, SchoolCapabilities.ReadAssistance,
                SchoolCapabilities.SearchLearners, SchoolCapabilities.FindAnyLearner],
            [
                .. SetupReads, .. VoucherReads, .. PlanReads, .. IncreaseReads,
                TypeAccess.Reads(SchoolTypes.Learner), TypeAccess.Reads(SchoolTypes.Guardian), TypeAccess.Reads(SchoolTypes.Enrolment),
                TypeAccess.Reads(SchoolTypes.FeeScheduleLine), TypeAccess.Reads(SchoolTypes.SubsidyGrant),
                // A cashier records what a programme paid. A line holds an LRN, which a cashier does not see.
                TypeAccess.Updates(SchoolTypes.BillingStatement), TypeAccess.Updates(SchoolTypes.BillingLine),
                TypeAccess.Writes(SchoolTypes.Instalment), TypeAccess.Posts(SchoolTypes.LedgerEntry),
            ]),
        new(SchoolRoles.Teacher, "Records scores for the classes they teach and attendance for the section they advise.",
            [SchoolCapabilities.ReadClassList, SchoolCapabilities.RecordGrades, SchoolCapabilities.ReadGrades, SchoolCapabilities.LockTerm,
                SchoolCapabilities.TakeAttendance, SchoolCapabilities.SearchLearners],
            [
                .. SetupReads, .. PolicyReads,
                TypeAccess.Reads(SchoolTypes.Class, "Teacher"),
                TypeAccess.Writes(SchoolTypes.ClassRecordItem, "Class.Teacher"), TypeAccess.Writes(SchoolTypes.Score, "Class.Teacher"),
                TypeAccess.Writes(SchoolTypes.LearningRating, "Class.Teacher"), TypeAccess.Writes(SchoolTypes.YearEndRating, "Class.Teacher"),
                TypeAccess.Reads(SchoolTypes.ScoreExcuse, "Class.Teacher"), TypeAccess.Reads(SchoolTypes.OutsideGrade, "Class.Teacher"),
                TypeAccess.Posts(SchoolTypes.TermLock, "Class.Teacher"), TypeAccess.Reads(SchoolTypes.TermReopening, "Class.Teacher"),
                TypeAccess.Reads(SchoolTypes.MovedTermDecision, "Class.Teacher"),
                TypeAccess.Writes(SchoolTypes.AttendanceDay, "Section.Adviser"),
            ]),
        new(SchoolRoles.Principal, "Sets up the school year and fees, and reads everything but health records.",
            [
                SchoolCapabilities.ReadStatement, SchoolCapabilities.ReadLearnerRecord, SchoolCapabilities.ReadClassList,
                SchoolCapabilities.CheckVouchers, SchoolCapabilities.ReadAssistance, SchoolCapabilities.ReadGrades, SchoolCapabilities.ReadAllGrades,
                SchoolCapabilities.LockTerm, SchoolCapabilities.LockAnyTerm, SchoolCapabilities.ReopenTerm, SchoolCapabilities.ReadStaffList,
                SchoolCapabilities.SearchLearners, SchoolCapabilities.FindAnyLearner, SchoolCapabilities.ReadAnySectionList, SchoolCapabilities.UndoCompletion,
                SchoolCapabilities.ReadIssuedReportCards, SchoolCapabilities.ReadAwards,
            ],
            [
                TypeAccess.Writes(SchoolTypes.Profile), .. SetupWrites, TypeAccess.Writes(SchoolTypes.FeeScheduleLine),
                TypeAccess.Writes(SchoolTypes.PaymentPlan), TypeAccess.Writes(SchoolTypes.PaymentPlanDate), TypeAccess.Reads(SchoolTypes.Instalment),
                TypeAccess.Writes(SchoolTypes.TuitionIncrease), TypeAccess.Writes(SchoolTypes.TuitionIncreaseUse), .. BillingDetailReads,
                TypeAccess.Reads(SchoolTypes.Learner), TypeAccess.Reads(SchoolTypes.Guardian),
                TypeAccess.Reads(SchoolTypes.LearnerDocument), TypeAccess.Reads(SchoolTypes.Enrolment) with { Steps = [EnrolmentMoves.UndoCompletion] },
                TypeAccess.Writes(SchoolTypes.GradingPolicy), TypeAccess.Writes(SchoolTypes.ApprovedWeights), .. ClassRecordReads,
                // Whoever records an excuse is the one who approved it, so a teacher does not.
                TypeAccess.Writes(SchoolTypes.ScoreExcuse), TypeAccess.Reads(SchoolTypes.OutsideGrade),
                TypeAccess.Posts(SchoolTypes.TermLock), TypeAccess.Posts(SchoolTypes.TermReopening), TypeAccess.Writes(SchoolTypes.MovedTermDecision),
                TypeAccess.Writes(SchoolTypes.HeadDecision), TypeAccess.Writes(SchoolTypes.AwardClearance), TypeAccess.Reads(SchoolTypes.RemedialMark),
                TypeAccess.Reads(SchoolTypes.AttendanceDay), TypeAccess.Reads(SchoolTypes.SubsidyGrant),
                TypeAccess.Reads(SchoolTypes.BillingStatement), TypeAccess.Reads(SchoolTypes.BillingLine), TypeAccess.Reads(SchoolTypes.LedgerEntry),
            ]),
        new(SchoolRoles.Auditor, "Reads records, changes nothing, and sees no family contacts.",
            [
                SchoolCapabilities.ReadStatement, SchoolCapabilities.CheckVouchers, SchoolCapabilities.ReadAssistance, SchoolCapabilities.ReadGrades,
                SchoolCapabilities.ReadAllGrades, SchoolCapabilities.SearchLearners, SchoolCapabilities.FindAnyLearner, SchoolCapabilities.ReadIssuedReportCards,
            ],
            [
                .. SetupReads, .. VoucherReads, .. PlanReads, .. IncreaseReads, .. BillingDetailReads, TypeAccess.Reads(SchoolTypes.Instalment), TypeAccess.Reads(SchoolTypes.Class),
                TypeAccess.Reads(SchoolTypes.Learner), TypeAccess.Reads(SchoolTypes.LearnerDocument), TypeAccess.Reads(SchoolTypes.Enrolment),
                .. PolicyReads, .. ClassRecordReads, TypeAccess.Reads(SchoolTypes.ScoreExcuse), TypeAccess.Reads(SchoolTypes.OutsideGrade),
                TypeAccess.Reads(SchoolTypes.TermLock), TypeAccess.Reads(SchoolTypes.TermReopening), TypeAccess.Reads(SchoolTypes.MovedTermDecision),
                TypeAccess.Reads(SchoolTypes.HeadDecision), TypeAccess.Reads(SchoolTypes.RemedialMark), TypeAccess.Reads(SchoolTypes.AttendanceDay),
                TypeAccess.Reads(SchoolTypes.FeeScheduleLine), TypeAccess.Reads(SchoolTypes.SubsidyGrant),
                TypeAccess.Reads(SchoolTypes.BillingStatement), TypeAccess.Reads(SchoolTypes.BillingLine), TypeAccess.Reads(SchoolTypes.LedgerEntry),
            ]),
        new(SchoolRoles.HealthOfficer, "Records the weight and height of learners. Sees no grades, accounts, addresses or LRNs.",
            [SchoolCapabilities.ReadHealthRecords, SchoolCapabilities.SearchLearners, SchoolCapabilities.FindAnyLearner],
            [.. SetupReads, TypeAccess.Reads(SchoolTypes.Learner), TypeAccess.Reads(SchoolTypes.Enrolment), TypeAccess.WritesUnseen(SchoolTypes.HealthRecord)]),
    ];
}
