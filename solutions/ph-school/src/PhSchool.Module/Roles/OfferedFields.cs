using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Roles;

/// <summary>
/// The fields each school role was given to read so far. A field of a later version is not in it, so it is given once,
/// and one that somebody took away from a role stays away.
/// </summary>
public sealed class OfferedFields
{
    public static readonly Guid TheOne = new("5b0f6a0e-2f7a-4c1e-9d3b-7c51a8f00027");

    public Guid Id { get; set; } = TheOne;

    /// <summary>Field names by role and content type.</summary>
    public Dictionary<string, List<string>> Fields { get; set; } = [];

    /// <summary>
    /// What a school that never wrote this down is given: every field that came after the first roles. Add each field of a
    /// later version here too, because such a school can skip versions.
    /// </summary>
    internal static readonly IReadOnlySet<(string Type, string Field)> NewWhenFirstKept = new HashSet<(string, string)>
    {
        (SchoolTypes.Learner, "MothersMaidenName"), (SchoolTypes.Learner, "MotherTongue"),
        (SchoolTypes.Learner, "NotTheSameAs"), (SchoolTypes.Learner, "ComparedBy"), (SchoolTypes.Learner, "ComparedOn"),
        (SchoolTypes.Enrolment, "MovedOn"), (SchoolTypes.Enrolment, "SectionsBefore"), (SchoolTypes.Enrolment, "UndoReason"), (SchoolTypes.Enrolment, "FirstAttendance"),
        (SchoolTypes.BillingLine, "CorrectionReason"), (SchoolTypes.BillingLine, "ReceivedBefore"),
        (SchoolTypes.HeadDecision, "CancelReason"),
    };

    internal static string KeyOf(Guid role, string contentType) => $"{role}:{contentType}";
}
