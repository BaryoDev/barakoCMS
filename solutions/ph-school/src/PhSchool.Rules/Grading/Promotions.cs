#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

public enum PromotionOutcome
{
    Promoted,

    /// <summary>One or two areas failed. The learner takes the Summer Remedial Class first.</summary>
    SummerRemedialClass,

    /// <summary>Goes up while clearing one or two areas as back subjects.</summary>
    ConditionallyPromoted,

    Retained,
}

/// <summary>One learning area at the end of the year. An area with parts is given once.</summary>
/// <param name="Name">As it is printed on the card.</param>
/// <param name="FinalGrade">Null while it is held.</param>
/// <param name="RemedialClassMark">Null until the Summer Remedial Class ends.</param>
/// <param name="PrerequisiteOf">Senior high subjects that need this one passed first.</param>
/// <param name="Doubts">What is open about the final grade. Left out, it is judged by the grade alone.</param>
public sealed record YearEndArea(
    string Name, int? FinalGrade, int? RemedialClassMark = null, IReadOnlyList<string>? PrerequisiteOf = null, Doubts? Doubts = null)
{
    public IReadOnlyList<string> PrerequisiteOf { get; init; } = PrerequisiteOf ?? [];
}

/// <summary>What the numbers say when an open question is answered another way.</summary>
/// <param name="NotPassed">The areas that are not passed then.</param>
public sealed record OtherOutcome(string Key, string Choice, PromotionOutcome Outcome, IReadOnlyList<string> NotPassed);

public sealed record ClearedArea(string Name, RemedialResult Remedial);

public sealed record PromotionResult(PromotionOutcome Outcome, string Reason)
{
    /// <summary>False when the school head must decide first. The outcome is then only what the numbers say.</summary>
    public bool IsFinal { get; init; } = true;

    public IReadOnlyList<string> FailedAreas { get; init; } = [];

    public IReadOnlyList<ClearedArea> Remedials { get; init; } = [];

    public IReadOnlyList<string> BackSubjects { get; init; } = [];

    /// <summary>The fewest terms the back subjects take, because only so many are allowed in one term.</summary>
    public int TermsForBackSubjects { get; init; }

    public IReadOnlyList<string> BlockedSubjects { get; init; } = [];

    /// <summary>Other outcomes, or the same outcome with other areas to clear.</summary>
    public IReadOnlyList<OtherOutcome> OtherOutcomes { get; init; } = [];

    /// <summary>True when an open rounding question decides whether an area passes.</summary>
    public bool DependsOnRounding { get; init; }

    /// <summary>True when an area passes or fails only because of the lowest grade of a report card.</summary>
    public bool DependsOnFloor { get; init; }

    public IReadOnlyList<AssumptionInForce> Assumptions { get; init; } = [];
}

public static class Promotions
{
    /// <summary>
    /// Decides from the learning areas alone. The general average is not asked for, because it does not
    /// promote anybody.
    /// </summary>
    /// <param name="policy">The rules of the grade level.</param>
    /// <param name="areas">Every learning area of the year, once each.</param>
    /// <param name="absence">The check of the learner's absences. Left out, absences are not looked at.</param>
    public static Answer<PromotionResult> Decide(GradingPolicy policy, IReadOnlyList<YearEndArea> areas, AbsenceResult? absence = null)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return NotComputed(policy);
        }

        if ((GeneralAverages.AreaListProblem(policy, [.. areas.Select(area => area.Name)]) ?? GradeProblem(areas)) is string problem)
        {
            return Answer<PromotionResult>.Refused(problem);
        }

        if (absence is { NoCredit: true })
        {
            return Answer<PromotionResult>.Given(WithoutCredit(policy, absence, [.. areas.Select(area => area.Name)]));
        }

        if (areas.Any(area => area.FinalGrade is null))
        {
            return Answer<PromotionResult>.Held(
                [.. areas.Where(area => area.FinalGrade is null).Select(area => $"{area.Name} has no final grade yet.")]);
        }

        List<YearEndArea> failed = [.. areas.Where(area => area.FinalGrade < rules.PassMark.Value)];
        if (areas.FirstOrDefault(area => area.RemedialClassMark is not null && !failed.Contains(area)) is YearEndArea passed)
        {
            return Answer<PromotionResult>.Refused($"{passed.Name} passed, so it has no remedial class mark.");
        }

        if (failed.Count > rules.Promotion.MostFailedForRemedial.Value && failed.Exists(area => area.RemedialClassMark is not null))
        {
            return Answer<PromotionResult>.Refused(
                $"{failed.Count} learning areas failed. The Summer Remedial Class is for at most {rules.Promotion.MostFailedForRemedial.Value}.");
        }

        bool remedialOver = failed.Exists(area => area.RemedialClassMark is not null);
        if (remedialOver && failed.Exists(area => area.RemedialClassMark is null))
        {
            return Answer<PromotionResult>.Held(
                [.. failed.Where(area => area.RemedialClassMark is null).Select(area => $"{area.Name} has no remedial class mark yet.")]);
        }

        PromotionResult result = remedialOver ? AfterRemedial(policy, rules, failed) : FromCount(policy, failed.Count, null, failed);
        return Answer<PromotionResult>.Given(WithAbsence(policy, WithOtherOutcomes(rules, result, areas), absence));
    }

    /// <summary>The same decision when only the numbers of failed areas are known.</summary>
    /// <param name="policy">The rules of the grade level.</param>
    /// <param name="failed">Learning areas with a final grade below the passing mark.</param>
    /// <param name="stillFailed">Those that also failed after the Summer Remedial Class, or null before it ends.</param>
    /// <param name="absence">The check of the learner's absences. Left out, absences are not looked at.</param>
    public static Answer<PromotionResult> FromCounts(GradingPolicy policy, int failed, int? stillFailed, AbsenceResult? absence = null)
    {
        if (policy.Numerical is null)
        {
            return NotComputed(policy);
        }

        if (failed < 0 || stillFailed < 0 || stillFailed > failed)
        {
            return Answer<PromotionResult>.Refused("The number that still fails is 0 up to the number that failed.");
        }

        return Answer<PromotionResult>.Given(absence is { NoCredit: true }
            ? WithoutCredit(policy, absence, [])
            : WithAbsence(policy, FromCount(policy, failed, stillFailed, []), absence));
    }

    private static Answer<PromotionResult> NotComputed(GradingPolicy policy) => Answer<PromotionResult>.Refused(
        TermGrading.NotNumerical(policy) + " Promotion is a decision the school records, not something worked out from ratings.");

    private static string? GradeProblem(IReadOnlyList<YearEndArea> areas) =>
        areas.Any(area => area.FinalGrade is < 0 or > 100 || area.RemedialClassMark is < 0 or > 100)
            ? "A final grade and a remedial class mark are 0 to 100."
            : null;

    private static PromotionResult AfterRemedial(
        GradingPolicy policy, NumericalGrading rules, List<YearEndArea> failed)
    {
        List<ClearedArea> remedials =
        [
            .. failed.Select(area => new ClearedArea(
                area.Name, Remedials.Compute(policy, area.FinalGrade!.Value, area.RemedialClassMark!.Value, area.Doubts).Value)),
        ];
        List<YearEndArea> still = [.. failed.Where((_, i) => !remedials[i].Remedial.Passed)];
        return FromCount(policy, failed.Count, still.Count, still) with
        {
            FailedAreas = [.. failed.Select(area => area.Name)],
            Remedials = remedials,
            Assumptions = AssumptionInForce.From(
                [rules.PassMark, rules.Promotion.RemedialGradeIsRounded, rules.HalfRounding, rules.Promotion.RetentionNeedsSchoolHead]),
        };
    }

    /// <summary>Decides again for every other answer to an open question behind one of the grades.</summary>
    private static PromotionResult WithOtherOutcomes(NumericalGrading rules, PromotionResult result, IReadOnlyList<YearEndArea> areas)
    {
        List<Doubts> doubts = [.. areas.Select(area => area.Doubts ?? Doubts.OfPrinted(rules, area.FinalGrade!.Value))];
        IEnumerable<OpenAnswer> answers = Doubts.AnswersIn(rules, doubts)
            .Concat(result.Remedials.Count > 0 ? Remedials.RoundingAnswers(rules) : [])
            .Distinct();
        List<string> notPassed = result.Remedials.Count > 0 ? [.. result.BackSubjects] : [.. result.FailedAreas];
        List<OtherOutcome> others = [];
        foreach (OpenAnswer answer in answers)
        {
            OtherOutcome other = OutcomeUnder(rules, answer, areas, doubts);
            if (other.Outcome != result.Outcome || !other.NotPassed.SequenceEqual(notPassed))
            {
                others.Add(other);
            }
        }

        return result with
        {
            OtherOutcomes = [.. others.DistinctBy(other => (other.Key, other.Outcome, string.Join("\n", other.NotPassed)))],
            DependsOnRounding = others.Exists(other => rules.IsAboutRounding(other.Key)),
            DependsOnFloor = others.Exists(other => rules.IsAboutTheFloor(other.Key)),
            Assumptions = Doubts.Merge([result.Assumptions, .. doubts.Select(open => open.Assumptions)]),
        };
    }

    /// <summary>An area that fails only under the other answer has no remedial class mark, so that class comes first.</summary>
    private static OtherOutcome OutcomeUnder(
        NumericalGrading rules, OpenAnswer answer, IReadOnlyList<YearEndArea> areas, List<Doubts> doubts)
    {
        List<(YearEndArea Area, int Grade)> failed =
            [.. areas.Select((area, i) => (area, doubts[i].Under(answer, area.FinalGrade!.Value))).Where(area => area.Item2 < rules.PassMark.Value)];
        bool Clears((YearEndArea Area, int Grade) area) => area.Area.RemedialClassMark is int mark
            && Remedials.Passes(rules, FinalGrading.Mean([area.Grade, mark]), answer);

        bool tooMany = failed.Count > rules.Promotion.MostFailedForRemedial.Value;
        List<string> still = [.. failed.Where(area => tooMany || !Clears(area)).Select(area => area.Area.Name)];
        PromotionOutcome outcome = tooMany ? PromotionOutcome.Retained
            : still.Count == 0 ? PromotionOutcome.Promoted
            : failed.Exists(area => area.Area.RemedialClassMark is null) ? PromotionOutcome.SummerRemedialClass
            : PromotionOutcome.ConditionallyPromoted;
        return new OtherOutcome(answer.Key, answer.Choice, outcome, still);
    }

    /// <summary>Over the limit without a decision, the outcome is only what the grades say.</summary>
    private static PromotionResult WithAbsence(GradingPolicy policy, PromotionResult result, AbsenceResult? absence)
    {
        if (absence is not { OverLimit: true })
        {
            return result;
        }

        return result with
        {
            IsFinal = result.IsFinal && !absence.SchoolHeadMustDecide,
            Reason = absence.SchoolHeadMustDecide
                ? $"{result.Reason} The learner was absent for more than {policy.Absences.LimitPercent.Value}% of the class days, "
                    + "and the school head has not decided what that means."
                : $"{result.Reason} The school head exempted the learner from the limit of absences.",
            Assumptions = Doubts.Merge(result.Assumptions, absence.Assumptions),
        };
    }

    /// <summary>The school head decided no credit, so no learning area of the year counts as passed.</summary>
    private static PromotionResult WithoutCredit(GradingPolicy policy, AbsenceResult absence, IReadOnlyList<string> areas)
    {
        PromotionRules promotion = policy.Numerical!.Promotion;
        return new PromotionResult(
            PromotionOutcome.Retained,
            $"The school head decided on {absence.Decision!.DecidedOn:yyyy-MM-dd} that the learner gets no credit because of absences.")
        {
            IsFinal = !promotion.RetentionNeedsSchoolHead.Value,
            FailedAreas = areas,
            Assumptions = Doubts.Merge(AssumptionInForce.From([promotion.RetentionNeedsSchoolHead]), absence.Assumptions),
        };
    }

    /// <param name="policy">The rules of the grade level.</param>
    /// <param name="failed">How many failed at the end of the year.</param>
    /// <param name="stillFailed">How many failed after the remedial class, or null before it ends.</param>
    /// <param name="open">The areas that are not passed now, when their names are known.</param>
    private static PromotionResult FromCount(
        GradingPolicy policy, int failed, int? stillFailed, IReadOnlyList<YearEndArea> open)
    {
        NumericalGrading rules = policy.Numerical!;
        PromotionRules promotion = rules.Promotion;
        int most = promotion.MostFailedForRemedial.Value;
        int now = stillFailed ?? failed;
        (PromotionOutcome outcome, string reason) = (failed, stillFailed) switch
        {
            (0, _) => (PromotionOutcome.Promoted, "Every learning area passed."),
            _ when failed > most => (PromotionOutcome.Retained, $"{failed} learning areas failed, which is more than {most}."),
            (_, null) => (PromotionOutcome.SummerRemedialClass, $"{failed} learning area(s) failed. The Summer Remedial Class comes first."),
            (_, 0) => (PromotionOutcome.Promoted, "Every failed learning area was passed after the Summer Remedial Class."),
            _ => (PromotionOutcome.ConditionallyPromoted, $"{stillFailed} learning area(s) still failed after the Summer Remedial Class."),
        };
        bool needsHead = outcome == PromotionOutcome.Retained && promotion.RetentionNeedsSchoolHead.Value;
        bool conditional = outcome == PromotionOutcome.ConditionallyPromoted;
        int perTerm = promotion.BackSubjectsPerTerm.Value;
        return new PromotionResult(
            outcome,
            needsHead ? reason + $" In {policy.GradeLevel} the school head decides before this is final." : reason)
        {
            IsFinal = !needsHead,
            FailedAreas = [.. open.Select(area => area.Name)],
            BackSubjects = conditional ? [.. open.Select(area => area.Name)] : [],
            TermsForBackSubjects = conditional ? (now + perTerm - 1) / perTerm : 0,
            BlockedSubjects = promotion.PrerequisiteBlocks.Value
                ? [.. open.SelectMany(area => area.PrerequisiteOf).Distinct(StringComparer.OrdinalIgnoreCase)]
                : [],
            Assumptions = AssumptionInForce.From([rules.PassMark, promotion.RetentionNeedsSchoolHead]),
        };
    }
}
