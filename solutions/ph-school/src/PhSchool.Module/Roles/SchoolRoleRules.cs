using barakoCMS.Models;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Roles;

/// <summary>
/// What one role may do with one content type. The owner path is the field, on the entry or on the
/// entry it points at, that has to name the caller.
/// </summary>
internal sealed record TypeAccess(string ContentType, bool Read, bool Create, bool Update, string? OwnerPath = null)
{
    public static TypeAccess Reads(string type, string? ownerPath = null) => new(type, true, false, false, ownerPath);

    public static TypeAccess Writes(string type, string? ownerPath = null) => new(type, true, true, true, ownerPath);

    public static TypeAccess Posts(string type) => new(type, true, true, false);
}

internal sealed record RoleDefaults(SeededRole Role, string Description, IReadOnlyList<string> Capabilities, IReadOnlyList<TypeAccess> Access);

/// <summary>Who may do what. No role may delete, and nobody but the registrar writes an enrolment.</summary>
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
    ];

    public static readonly IReadOnlyList<RoleDefaults> All =
    [
        new(SchoolRoles.Registrar, "Keeps learners, guardians, sections and enrolment.",
            [SchoolCapabilities.TakeEnrolmentStep, SchoolCapabilities.ReadLearnerRecord, SchoolCapabilities.ReadClassList],
            [
                TypeAccess.Reads(SchoolTypes.Profile), .. SetupWrites,
                TypeAccess.Writes(SchoolTypes.Learner), TypeAccess.Writes(SchoolTypes.Guardian),
                TypeAccess.Writes(SchoolTypes.LearnerDocument), TypeAccess.Writes(SchoolTypes.Enrolment),
                TypeAccess.Writes(SchoolTypes.SubsidyGrant),
                TypeAccess.Reads(SchoolTypes.ClassRecordItem), TypeAccess.Reads(SchoolTypes.Score),
                TypeAccess.Reads(SchoolTypes.AttendanceDay), TypeAccess.Reads(SchoolTypes.FeeScheduleLine),
                TypeAccess.Reads(SchoolTypes.BillingLine),
            ]),
        new(SchoolRoles.Cashier, "Posts charges and payments. Sees no grades.",
            [SchoolCapabilities.PostToLedger, SchoolCapabilities.ReadStatement],
            [
                .. SetupReads,
                TypeAccess.Reads(SchoolTypes.Learner), TypeAccess.Reads(SchoolTypes.Guardian), TypeAccess.Reads(SchoolTypes.Enrolment),
                TypeAccess.Reads(SchoolTypes.FeeScheduleLine), TypeAccess.Reads(SchoolTypes.SubsidyGrant),
                TypeAccess.Writes(SchoolTypes.BillingLine), TypeAccess.Posts(SchoolTypes.LedgerEntry),
            ]),
        new(SchoolRoles.Teacher, "Records scores for the classes they teach and attendance for the section they advise.",
            [SchoolCapabilities.ReadClassList],
            [
                .. SetupReads,
                TypeAccess.Reads(SchoolTypes.Class, "Teacher"),
                TypeAccess.Reads(SchoolTypes.Learner), TypeAccess.Reads(SchoolTypes.Enrolment),
                TypeAccess.Writes(SchoolTypes.ClassRecordItem, "Class.Teacher"), TypeAccess.Writes(SchoolTypes.Score, "Class.Teacher"),
                TypeAccess.Writes(SchoolTypes.AttendanceDay, "Section.Adviser"),
            ]),
        new(SchoolRoles.Principal, "Sets up the school year and fees, and reads everything.",
            [SchoolCapabilities.ReadStatement, SchoolCapabilities.ReadLearnerRecord, SchoolCapabilities.ReadClassList],
            [
                TypeAccess.Writes(SchoolTypes.Profile), .. SetupWrites, TypeAccess.Writes(SchoolTypes.FeeScheduleLine),
                TypeAccess.Reads(SchoolTypes.Learner), TypeAccess.Reads(SchoolTypes.Guardian),
                TypeAccess.Reads(SchoolTypes.LearnerDocument), TypeAccess.Reads(SchoolTypes.Enrolment),
                TypeAccess.Reads(SchoolTypes.ClassRecordItem), TypeAccess.Reads(SchoolTypes.Score),
                TypeAccess.Reads(SchoolTypes.AttendanceDay), TypeAccess.Reads(SchoolTypes.SubsidyGrant),
                TypeAccess.Reads(SchoolTypes.BillingLine), TypeAccess.Reads(SchoolTypes.LedgerEntry),
            ]),
        new(SchoolRoles.Auditor, "Reads records, changes nothing, and sees no family contacts.",
            [SchoolCapabilities.ReadStatement],
            [
                .. SetupReads, TypeAccess.Reads(SchoolTypes.Class),
                TypeAccess.Reads(SchoolTypes.Learner), TypeAccess.Reads(SchoolTypes.LearnerDocument), TypeAccess.Reads(SchoolTypes.Enrolment),
                TypeAccess.Reads(SchoolTypes.ClassRecordItem), TypeAccess.Reads(SchoolTypes.Score), TypeAccess.Reads(SchoolTypes.AttendanceDay),
                TypeAccess.Reads(SchoolTypes.FeeScheduleLine), TypeAccess.Reads(SchoolTypes.SubsidyGrant),
                TypeAccess.Reads(SchoolTypes.BillingLine), TypeAccess.Reads(SchoolTypes.LedgerEntry),
            ]),
    ];
}
