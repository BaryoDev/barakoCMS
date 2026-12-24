namespace PhSchool.Rules.Enrolments;

/// <summary>
/// Something that stops a step, or a flag when <see cref="Blocks"/> is false. The message never holds
/// learner data, so it is safe to log.
/// </summary>
public sealed record EnrolmentProblem(string Code, bool Blocks, string Message);

public static class EnrolmentCodes
{
    public const string StepNotAllowed = "enrolment.step.not-allowed";
    public const string NotAnApplication = "enrolment.application.wrong-status";
    public const string LearnerMismatch = "enrolment.learner.mismatch";
    public const string PolicyMismatch = "enrolment.policy.school-year-mismatch";
    public const string LrnMissing = "enrolment.lrn.missing";
    public const string LrnFormat = "enrolment.lrn.format";
    public const string BirthDateAfterCutOff = "enrolment.birth-date.after-cut-off";
    public const string AlreadyEnrolled = "enrolment.year.already-enrolled";
    public const string DocumentMissing = "enrolment.document.missing";
    public const string AssessmentMissing = "enrolment.assessment.missing";
    public const string ReasonMissing = "enrolment.reason.missing";
    public const string SectionMissing = "enrolment.section.missing";
    public const string SectionMismatch = "enrolment.section.mismatch";
    public const string SectionFull = "enrolment.section.full";
    public const string SectionCapacityUnknown = "enrolment.section.capacity-unknown";
    public const string DatesNotSet = "enrolment.policy.dates-not-set";
    public const string DateOutsideYear = "enrolment.date.outside-school-year";
    public const string BeforeEarlierEnded = "enrolment.date.before-earlier-ended";
    public const string LeftBeforeEnrolled = "enrolment.date.before-enrolled";
}
