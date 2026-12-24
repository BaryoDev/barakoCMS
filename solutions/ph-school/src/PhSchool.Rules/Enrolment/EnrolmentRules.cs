using PhSchool.Rules.Model;

namespace PhSchool.Rules.Enrolments;

/// <summary>What the checks need to know. The caller loads it, the rules only read it.</summary>
public sealed record EnrolmentContext(Learner Learner, LearnerOrigin Origin, EnrolmentPolicy Policy)
{
    public IReadOnlyCollection<string> DocumentsReceived { get; init; } = [];

    /// <summary>
    /// Every other enrolment of this learner in the school year, and every enrolment in the section.
    /// Repeats and the enrolment itself are ignored.
    /// </summary>
    public IReadOnlyCollection<Enrolment> OtherEnrolments { get; init; } = [];

    public bool HasAssessment { get; init; }

    public Section? Section { get; init; }

    /// <summary>Null when the school has not set one. That is flagged, not treated as unlimited in silence.</summary>
    public int? SectionCapacity { get; init; }
}

/// <summary>A step to take. The enrolment record has no place for the reason, so the caller stores it.</summary>
public sealed record EnrolmentStep(EnrolmentStatus To, DateOnly On, string? Reason = null);

/// <summary>
/// The enrolment after the step, or null when something blocks it. The age is null only when the birth
/// date is after the cut-off date.
/// </summary>
public sealed record EnrolmentDecision(Enrolment? Enrolment, Age? AgeOnCutOff, IReadOnlyList<EnrolmentProblem> Problems)
{
    public bool Allowed => Enrolment is not null;
}

public static class EnrolmentRules
{
    /// <summary>Checks a new application before it is saved.</summary>
    public static EnrolmentDecision CheckApplication(Enrolment application, EnrolmentContext context)
    {
        var problems = new List<EnrolmentProblem>();
        if (application.Status != EnrolmentStatus.Applied)
        {
            problems.Add(Blocking(EnrolmentCodes.NotAnApplication, "A new enrolment starts as an application."));
        }

        problems.AddRange(CheckRecord(application, context));
        problems.AddRange(CheckEntry(application, EnrolmentStatus.Applied, context));
        return Decide(application, context, problems);
    }

    public static EnrolmentDecision Take(Enrolment enrolment, EnrolmentStep step, EnrolmentContext context)
    {
        EnrolmentTransition? transition = EnrolmentTransitions.Find(enrolment.Status, step.To);
        if (transition is null)
        {
            string message = $"An enrolment that is {Name(enrolment.Status)} cannot become {Name(step.To)}.";
            return Decide(enrolment, context, [Blocking(EnrolmentCodes.StepNotAllowed, message)]);
        }

        List<EnrolmentProblem> problems = [.. CheckRecord(enrolment, context)];
        if (step.To is EnrolmentStatus.Assessed or EnrolmentStatus.Enrolled)
        {
            problems.AddRange(CheckEntry(enrolment, step.To, context));
        }

        problems.AddRange(CheckDate(enrolment, step, context));
        problems.AddRange(CheckNeeds(transition.Needs, enrolment, step, context));
        return Decide(Apply(enrolment, step, context), context, problems);
    }

    private static Enrolment Apply(Enrolment enrolment, EnrolmentStep step, EnrolmentContext context) => step.To switch
    {
        EnrolmentStatus.Assessed => enrolment with { Status = step.To },
        EnrolmentStatus.Enrolled => enrolment with { Status = step.To, EnrolledOn = step.On, SectionId = context.Section?.Id },
        EnrolmentStatus.Completed => enrolment with { Status = step.To },
        EnrolmentStatus.Cancelled when enrolment.EnrolledOn is null => enrolment with { Status = step.To },
        _ => enrolment with { Status = step.To, LeftOn = step.On },
    };

    private static IEnumerable<EnrolmentProblem> CheckRecord(Enrolment enrolment, EnrolmentContext context)
    {
        if (enrolment.LearnerId != context.Learner.Id)
        {
            yield return Blocking(EnrolmentCodes.LearnerMismatch, "The enrolment belongs to another learner.");
        }

        if (enrolment.SchoolYear != context.Policy.SchoolYear)
        {
            yield return Blocking(EnrolmentCodes.PolicyMismatch, "The enrolment policy is for another school year.");
        }

        if (context.Learner.Lrn is not string lrn)
        {
            yield return Flag(EnrolmentCodes.LrnMissing, "The learner has no LRN yet. Add it when DepEd issues one.");
        }
        else if (!Lrn.HasValidFormat(lrn))
        {
            // A clerk must still be able to record that a learner left.
            yield return new EnrolmentProblem(
                EnrolmentCodes.LrnFormat,
                enrolment.Status is EnrolmentStatus.Applied or EnrolmentStatus.Assessed,
                $"An LRN is exactly {Lrn.Length} digits, with no spaces or letters.");
        }
    }

    private static IEnumerable<EnrolmentProblem> CheckEntry(Enrolment enrolment, EnrolmentStatus to, EnrolmentContext context)
    {
        if (context.Learner.BirthDate > context.Policy.AgeCutOff.Date)
        {
            yield return Blocking(EnrolmentCodes.BirthDateAfterCutOff, "The birth date is after the date ages are counted on. Check the birth date.");
        }

        if (Others(enrolment, context).Any(other =>
            other.LearnerId == enrolment.LearnerId
            && other.SchoolYear == enrolment.SchoolYear
            && EnrolmentTransitions.HoldsTheYear(other.Status)))
        {
            yield return Blocking(EnrolmentCodes.AlreadyEnrolled, "The learner already has an enrolment for this school year.");
        }

        var received = context.DocumentsReceived.ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<DocumentRequirement> missing = context.Policy.Documents.Where(document =>
            StepOrder(document.NeededFor) <= StepOrder(to)
            && document.AppliesTo(enrolment.GradeLevel, context.Origin)
            && !received.Contains(document.Code));
        foreach (DocumentRequirement document in missing)
        {
            yield return new EnrolmentProblem(EnrolmentCodes.DocumentMissing, document.Blocks, $"Missing document: {document.Name}.");
        }
    }

    private static IEnumerable<EnrolmentProblem> CheckDate(Enrolment enrolment, EnrolmentStep step, EnrolmentContext context)
    {
        if (step.To == EnrolmentStatus.Cancelled && enrolment.EnrolledOn is null)
        {
            // An application that is cancelled keeps no date.
            yield break;
        }

        SchoolYearDates? dates = context.Policy.Dates;
        if (dates is null)
        {
            yield return Flag(EnrolmentCodes.DatesNotSet, "The dates of the school year are not set, so the date of this step is only roughly checked.");
        }

        int startYear = enrolment.SchoolYear.StartYear;
        var endOfNextYear = new DateOnly(startYear + 1, 12, 31);
        DateOnly first = dates?.EnrolmentOpens ?? new DateOnly(startYear, 1, 1);

        // A school closes its records after the last day of the year.
        DateOnly last = dates is null || step.To == EnrolmentStatus.Completed ? endOfNextYear : dates.LastDay;
        if (step.On < first || step.On > last)
        {
            yield return Blocking(EnrolmentCodes.DateOutsideYear, "The date is outside the school year.");
        }

        if (step.On < enrolment.EnrolledOn)
        {
            yield return Blocking(EnrolmentCodes.LeftBeforeEnrolled, "The date is before the date of enrolment.");
        }

        // A cancelled enrolment was a mistake, so its dates hold nothing back.
        if (step.To == EnrolmentStatus.Enrolled && Others(enrolment, context).Any(other =>
            other.LearnerId == enrolment.LearnerId && other.Status != EnrolmentStatus.Cancelled && other.LeftOn > step.On))
        {
            yield return Blocking(EnrolmentCodes.BeforeEarlierEnded, "The date is before the learner's earlier enrolment ended.");
        }
    }

    private static IEnumerable<EnrolmentProblem> CheckNeeds(
        StepNeeds needs,
        Enrolment enrolment,
        EnrolmentStep step,
        EnrolmentContext context)
    {
        if (needs.HasFlag(StepNeeds.Assessment) && !context.HasAssessment)
        {
            yield return Blocking(EnrolmentCodes.AssessmentMissing, "The fees are not assessed yet.");
        }

        if (needs.HasFlag(StepNeeds.Reason) && string.IsNullOrWhiteSpace(step.Reason))
        {
            yield return Blocking(EnrolmentCodes.ReasonMissing, "This step needs a reason.");
        }

        if (needs.HasFlag(StepNeeds.Section) && CheckSection(enrolment, context) is EnrolmentProblem problem)
        {
            yield return problem;
        }
    }

    private static EnrolmentProblem? CheckSection(Enrolment enrolment, EnrolmentContext context)
    {
        if (context.Section is not Section section)
        {
            return Blocking(EnrolmentCodes.SectionMissing, "Choose a section first.");
        }

        if (section.GradeLevel != enrolment.GradeLevel || section.SchoolYear != enrolment.SchoolYear)
        {
            return Blocking(EnrolmentCodes.SectionMismatch, "The section is for another grade level or school year.");
        }

        if (context.SectionCapacity is not int capacity)
        {
            return Flag(EnrolmentCodes.SectionCapacityUnknown, "The section has no limit set, so the system cannot tell if it is full.");
        }

        int seated = Others(enrolment, context).Count(other => other.SectionId == section.Id && other.Status == EnrolmentStatus.Enrolled);
        return seated >= capacity
            ? Blocking(EnrolmentCodes.SectionFull, $"The section is full. It has {seated} of {capacity} learners.")
            : null;
    }

    private static IEnumerable<Enrolment> Others(Enrolment enrolment, EnrolmentContext context) =>
        context.OtherEnrolments.Where(other => other.Id != enrolment.Id).DistinctBy(other => other.Id);

    private static EnrolmentDecision Decide(Enrolment result, EnrolmentContext context, IReadOnlyList<EnrolmentProblem> problems)
    {
        DateOnly cutOff = context.Policy.AgeCutOff.Date;
        Age? age = context.Learner.BirthDate > cutOff ? null : Age.On(context.Learner.BirthDate, cutOff);
        return new EnrolmentDecision(problems.Any(problem => problem.Blocks) ? null : result, age, problems);
    }

    private static int StepOrder(EnrolmentStatus status) => status switch
    {
        EnrolmentStatus.Applied => 0,
        EnrolmentStatus.Assessed => 1,
        EnrolmentStatus.Enrolled => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(status), "A document can be needed to apply, to be assessed or to enrol."),
    };

    private static string Name(EnrolmentStatus status) => status switch
    {
        EnrolmentStatus.Applied => "an application",
        EnrolmentStatus.Assessed => "assessed",
        EnrolmentStatus.Enrolled => "enrolled",
        EnrolmentStatus.TransferredOut => "transferred out",
        EnrolmentStatus.Dropped => "dropped",
        EnrolmentStatus.Completed => "completed",
        EnrolmentStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    private static EnrolmentProblem Blocking(string code, string message) => new(code, true, message);

    private static EnrolmentProblem Flag(string code, string message) => new(code, false, message);
}
