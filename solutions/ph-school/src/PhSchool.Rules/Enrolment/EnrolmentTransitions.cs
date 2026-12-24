using PhSchool.Rules.Model;

namespace PhSchool.Rules.Enrolments;

/// <summary>What a step needs beyond the checks every step makes.</summary>
[Flags]
public enum StepNeeds
{
    None = 0,
    Assessment = 1,
    Section = 2,
    Reason = 4,
}

public sealed record EnrolmentTransition(EnrolmentStatus From, EnrolmentStatus To, StepNeeds Needs);

/// <summary>
/// The steps an enrolment can take. A learner who left and comes back in the same year gets a new
/// enrolment, so the record of leaving stays as it was.
/// </summary>
public static class EnrolmentTransitions
{
    public static IReadOnlyList<EnrolmentTransition> All { get; } =
    [
        new(EnrolmentStatus.Applied, EnrolmentStatus.Assessed, StepNeeds.Assessment),
        new(EnrolmentStatus.Applied, EnrolmentStatus.Cancelled, StepNeeds.Reason),
        new(EnrolmentStatus.Assessed, EnrolmentStatus.Enrolled, StepNeeds.Assessment | StepNeeds.Section),
        new(EnrolmentStatus.Assessed, EnrolmentStatus.Cancelled, StepNeeds.Reason),
        new(EnrolmentStatus.Enrolled, EnrolmentStatus.Completed, StepNeeds.None),
        new(EnrolmentStatus.Enrolled, EnrolmentStatus.TransferredOut, StepNeeds.Reason),
        new(EnrolmentStatus.Enrolled, EnrolmentStatus.Dropped, StepNeeds.Reason),
        new(EnrolmentStatus.Enrolled, EnrolmentStatus.Cancelled, StepNeeds.Reason),
    ];

    public static EnrolmentTransition? Find(EnrolmentStatus from, EnrolmentStatus to) =>
        All.FirstOrDefault(transition => transition.From == from && transition.To == to);

    /// <summary>
    /// Whether the enrolment takes up the learner's one place for the school year. A completed one does,
    /// because the year is finished. A learner who left can enrol again.
    /// </summary>
    public static bool HoldsTheYear(EnrolmentStatus status) =>
        status is EnrolmentStatus.Applied or EnrolmentStatus.Assessed or EnrolmentStatus.Enrolled or EnrolmentStatus.Completed;
}
