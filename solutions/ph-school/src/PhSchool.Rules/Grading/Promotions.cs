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
public sealed record YearEndArea(
    string Name, int? FinalGrade, int? RemedialClassMark = null, IReadOnlyList<string>? PrerequisiteOf = null)
{
    public IReadOnlyList<string> PrerequisiteOf { get; init; } = PrerequisiteOf ?? [];
}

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

    /// <summary>True when an open rounding question decides whether a remedial grade passes.</summary>
    public bool DependsOnRounding { get; init; }

    public IReadOnlyList<AssumptionInForce> Assumptions { get; init; } = [];
}

public static class Promotions
{
    /// <summary>
    /// Decides from the learning areas alone. The general average is not asked for, because it does not
    /// promote anybody.
    /// </summary>
    public static Answer<PromotionResult> Decide(GradingPolicy policy, IReadOnlyList<YearEndArea> areas)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return NotComputed(policy);
        }

        if ((GeneralAverages.AreaListProblem(rules, [.. areas.Select(area => area.Name)]) ?? GradeProblem(areas)) is string problem)
        {
            return Answer<PromotionResult>.Refused(problem);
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

        return remedialOver ? AfterRemedial(policy, rules, failed) : FromCount(policy, failed.Count, null, failed);
    }

    /// <summary>The same decision when only the numbers of failed areas are known.</summary>
    /// <param name="policy">The rules of the grade level.</param>
    /// <param name="failed">Learning areas with a final grade below the passing mark.</param>
    /// <param name="stillFailed">Those that also failed after the Summer Remedial Class, or null before it ends.</param>
    public static Answer<PromotionResult> FromCounts(GradingPolicy policy, int failed, int? stillFailed)
    {
        if (policy.Numerical is null)
        {
            return NotComputed(policy);
        }

        return failed < 0 || stillFailed < 0 || stillFailed > failed
            ? Answer<PromotionResult>.Refused("The number that still fails is 0 up to the number that failed.")
            : FromCount(policy, failed, stillFailed, []);
    }

    private static Answer<PromotionResult> NotComputed(GradingPolicy policy) => Answer<PromotionResult>.Refused(
        TermGrading.NotNumerical(policy) + " Promotion is a decision the school records, not something worked out from ratings.");

    private static string? GradeProblem(IReadOnlyList<YearEndArea> areas) =>
        areas.Any(area => area.FinalGrade is < 0 or > 100 || area.RemedialClassMark is < 0 or > 100)
            ? "A final grade and a remedial class mark are 0 to 100."
            : null;

    private static Answer<PromotionResult> AfterRemedial(
        GradingPolicy policy, NumericalGrading rules, List<YearEndArea> failed)
    {
        List<ClearedArea> remedials =
        [
            .. failed.Select(area => new ClearedArea(
                area.Name, Remedials.Compute(policy, area.FinalGrade!.Value, area.RemedialClassMark!.Value).Value)),
        ];
        List<YearEndArea> still = [.. failed.Where((_, i) => !remedials[i].Remedial.Passed)];
        PromotionResult result = FromCount(policy, failed.Count, still.Count, still).Value;
        return Answer<PromotionResult>.Given(result with
        {
            FailedAreas = [.. failed.Select(area => area.Name)],
            Remedials = remedials,
            DependsOnRounding = remedials.Exists(area => area.Remedial.PassDependsOnRounding),
            Assumptions = AssumptionInForce.From(
                [rules.PassMark, rules.Promotion.RemedialGradeIsRounded, rules.HalfRounding, rules.Promotion.RetentionNeedsSchoolHead]),
        });
    }

    /// <param name="policy">The rules of the grade level.</param>
    /// <param name="failed">How many failed at the end of the year.</param>
    /// <param name="stillFailed">How many failed after the remedial class, or null before it ends.</param>
    /// <param name="open">The areas that are not passed now, when their names are known.</param>
    private static Answer<PromotionResult> FromCount(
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
        return Answer<PromotionResult>.Given(new PromotionResult(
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
        });
    }
}
