using barakoCMS.Models;
using PhSchool.Rules.Model;

namespace PhSchool.Module.ContentTypes;

/// <summary>One allowed move of an enrolment.</summary>
public sealed record EnrolmentMove(string Name, EnrolmentStatus From, EnrolmentStatus To, string? RequiredField = null)
{
    internal StateTransition ToTransition() => new()
    {
        Name = Name,
        From = From.ToString(),
        To = To.ToString(),
        RequiredFields = RequiredField is null ? [] : [RequiredField],
        OptionalFields = RequiredField == "LeftOn" ? ["LeaveReason"] : [],
    };
}

public static class EnrolmentMoves
{
    public static readonly IReadOnlyList<EnrolmentMove> All =
    [
        new("Assess", EnrolmentStatus.Applied, EnrolmentStatus.Assessed),
        new("Enrol", EnrolmentStatus.Assessed, EnrolmentStatus.Enrolled, "EnrolledOn"),
        new("TransferOut", EnrolmentStatus.Enrolled, EnrolmentStatus.TransferredOut, "LeftOn"),
        new("Drop", EnrolmentStatus.Enrolled, EnrolmentStatus.Dropped, "LeftOn"),
        new("Complete", EnrolmentStatus.Enrolled, EnrolmentStatus.Completed),
        new("CancelApplication", EnrolmentStatus.Applied, EnrolmentStatus.Cancelled),
        new("CancelAssessment", EnrolmentStatus.Assessed, EnrolmentStatus.Cancelled),
        new("Reopen", EnrolmentStatus.Cancelled, EnrolmentStatus.Applied),
    ];
}
