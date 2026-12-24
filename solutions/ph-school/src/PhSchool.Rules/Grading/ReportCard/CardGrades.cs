#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading.ReportCard;

/// <summary>One line of the card with what was worked out from its term grades.</summary>
/// <param name="Marks">For an area graded in parts, the averages of its parts.</param>
/// <param name="Final">Null before the year ends and while a term is held.</param>
internal sealed record CardArea(GradeLine Line, bool IsComposite, IReadOnlyList<TermMark> Marks, FinalGradeResult? Final);

/// <summary>Every result a card prints, worked out from the term grades and the attendance on the same card.</summary>
/// <param name="Notes">Printed: why a result is blank.</param>
/// <param name="StaffNotes">Not printed: what another answer to an open question changes.</param>
internal sealed record CardGrades(
    IReadOnlyList<CardArea> Areas,
    GeneralAverageResult? Average,
    PromotionResult? Promotion,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> StaffNotes)
{
    public static Answer<CardGrades> WorkOut(GradingPolicy policy, NumericalCardInput input)
    {
        bool yearEnd = input.ThroughTerm == policy.Terms.Value;
        List<CardArea> areas = [];
        GradeLine? above = null;
        for (int i = 0; i < input.Lines.Count; i++)
        {
            GradeLine line = input.Lines[i];
            above = line.IsPart ? above : line;
            List<GradeLine> parts = line.IsPart ? [] : [.. input.Lines.Skip(i + 1).TakeWhile(next => next.IsPart)];
            Answer<CardArea> area = line.IsPart && PartProblem(line, above) is string wrong
                ? Answer<CardArea>.Refused(wrong)
                : AreaOf(policy, line.IsPart ? line with { TermsTaught = above!.TermsTaught } : line, parts, input.ThroughTerm, yearEnd);
            if (!area.IsGiven)
            {
                return Answer<CardGrades>.Refused([.. area.Reasons.Select(reason => $"{line.LearningArea}: {reason}")]);
            }

            areas.Add(area.Value);
        }

        List<CardArea> counted = [.. areas.Where(area => !area.Line.IsPart)];
        if (GeneralAverages.AreaListProblem(policy, [.. counted.Select(area => area.Line.LearningArea)]) is string problem)
        {
            return Answer<CardGrades>.Refused(problem);
        }

        return yearEnd
            ? YearEnd(policy, input, areas, counted)
            : Answer<CardGrades>.Given(new CardGrades(areas, null, null, [], []));
    }

    private static string? PartProblem(GradeLine part, GradeLine? above) =>
        above is null ? "It is a part, and the learning area it belongs to is not above it."
        : part is { Units: null, TermsTaught: null, RemedialClassMark: null, PrerequisiteOf: null } ? null
        : "Units, terms taught, a remedial class mark and prerequisites belong to the whole learning area, not to a part.";

    private static Answer<CardArea> AreaOf(
        GradingPolicy policy, GradeLine line, IReadOnlyList<GradeLine> parts, int throughTerm, bool yearEnd)
    {
        IReadOnlyList<TermMark> SoFar(GradeLine of) => [.. of.Terms.Where(mark => mark.Term <= throughTerm)];

        if (parts.Count == 0)
        {
            Answer<FinalGradeResult> final = FinalGrading.Compute(policy, line.Terms, line.TermsTaught);
            return final.State == AnswerState.Refused
                ? Answer<CardArea>.Refused(final.Reasons)
                : Answer<CardArea>.Given(new CardArea(line, false, SoFar(line), yearEnd && final.IsGiven ? final.Value : null));
        }

        if (line.Terms.Count > 0)
        {
            return Answer<CardArea>.Refused("Its term grades come from its parts, so it cannot also bring its own.");
        }

        Answer<CompositeResult> whole = CompositeGrading.Compute(
            policy, line.LearningArea, [.. parts.Select(part => new CompositePart(part.LearningArea, part.Terms))], line.TermsTaught);
        return whole.IsGiven
            ? Answer<CardArea>.Given(new CardArea(
                line,
                true,
                [.. whole.Value.Terms.Where(mark => mark.Term <= throughTerm)],
                yearEnd && whole.Value.Final.IsGiven ? whole.Value.Final.Value : null))
            : Answer<CardArea>.Refused(whole.Reasons);
    }

    private static Answer<CardGrades> YearEnd(
        GradingPolicy policy, NumericalCardInput input, IReadOnlyList<CardArea> areas, IReadOnlyList<CardArea> counted)
    {
        List<string> notes = [];
        Answer<AbsenceResult>? absence = AbsenceOf(policy, input);
        if (absence is null && input.AbsenceDecision is not null)
        {
            return Answer<CardGrades>.Refused("A decision about absences needs the class days and the days absent of every term.");
        }

        if (absence is { IsGiven: false })
        {
            return Answer<CardGrades>.Refused(absence.Reasons);
        }

        List<string> missing = [.. counted.Where(area => area.Final is null).Select(area => area.Line.LearningArea)];
        if (missing.Count > 0)
        {
            notes.Add($"General average and promotion: not worked out yet, because there is no final grade for {string.Join(", ", missing)}.");
        }

        Answer<GeneralAverageResult> average = GeneralAverages.Compute(
            policy, [.. counted.Select(area => new GradedArea(area.Line.LearningArea, area.Final?.Grade, area.Line.Units, area.Final?.Doubts))]);
        if (!average.IsGiven && missing.Count == 0)
        {
            notes.Add($"General average: not worked out. {string.Join(" ", average.Reasons)}");
        }

        Answer<PromotionResult> decided = Promotions.Decide(
            policy,
            [.. counted.Select(area => new YearEndArea(
                area.Line.LearningArea, area.Final?.Grade, area.Line.RemedialClassMark, area.Line.PrerequisiteOf, area.Final?.Doubts))],
            absence?.Value);
        PromotionResult? promotion = decided.IsGiven ? decided.Value : null;
        if (decided.State == AnswerState.Refused || DecisionProblem(promotion, input.Decision, absence?.Value) is not null)
        {
            return Answer<CardGrades>.Refused(
                decided.State == AnswerState.Refused ? decided.Reasons : [DecisionProblem(promotion, input.Decision, absence?.Value)!]);
        }

        if (promotion is not null)
        {
            notes.AddRange(promotion.Remedials.Select(RemedialNote));
            notes.AddRange(absence is null ? ["Attendance is not complete, so the limit of absences was not checked."] : []);
        }

        GeneralAverageResult? given = average.IsGiven ? average.Value : null;
        return Answer<CardGrades>.Given(new CardGrades(areas, given, promotion, notes, [.. ForStaff(areas, given, promotion, absence?.Value)]));
    }

    /// <summary>Null when a term has no class days or no days absent yet.</summary>
    private static Answer<AbsenceResult>? AbsenceOf(GradingPolicy policy, NumericalCardInput input)
    {
        List<TermAttendance> terms = [.. input.Attendance.Where(term => term is { ClassDays: not null, Absent: not null })];
        return terms.Count == policy.Terms.Value
            ? Absences.Check(policy, terms.Sum(term => term.ClassDays!.Value), terms.Sum(term => term.Absent!.Value), input.AbsenceDecision)
            : null;
    }

    private static string? DecisionProblem(PromotionResult? promotion, SchoolHeadDecision? decision, AbsenceResult? absence) => decision switch
    {
        null => null,
        _ when string.IsNullOrWhiteSpace(decision.Reason) => "The school head's decision needs a reason.",
        _ when promotion is null => "The school head's decision on promotion comes after every final grade.",
        _ when promotion.IsFinal => $"The grades already settle the promotion, so the school head's decision does not belong on this card. {promotion.Reason}",
        _ when absence is { SchoolHeadMustDecide: true } => "The learner is over the limit of absences. The school head's decision on that comes first.",
        _ => null,
    };

    private static string RemedialNote(ClearedArea area) =>
        $"{area.Name}: final grade {area.Remedial.FinalGrade}, Summer Remedial Class {area.Remedial.RemedialClassMark}, "
        + (area.Remedial.RecomputedFinalGrade is int grade ? $"new final grade {grade}. " : "tested as an exact average. ")
        + (area.Remedial.Passed ? "Passed." : "Did not pass.");

    private static IEnumerable<string> ForStaff(
        IReadOnlyList<CardArea> areas, GeneralAverageResult? average, PromotionResult? promotion, AbsenceResult? absence)
    {
        foreach (CardArea area in areas.Where(area => area.Final is not null))
        {
            foreach (OtherReading other in area.Final!.OtherReadings.Where(other => other.Passed != area.Final.Passed))
            {
                string passes = other.Passed == true ? "pass" : "fail";
                yield return $"{area.Line.LearningArea}: the final grade {area.Final.Grade} would be {other.Grade} and {passes} with this answer: {other.Choice} ({other.Key}).";
            }
        }

        foreach (OtherReading other in average?.OtherReadings ?? [])
        {
            yield return $"The general average {average!.Average} would be {other.Grade} with this answer: {other.Choice} ({other.Key}).";
        }

        foreach (OtherOutcome other in promotion?.OtherOutcomes ?? [])
        {
            yield return $"The promotion would be {other.Outcome} with this answer: {other.Choice} ({other.Key}).";
        }

        if (promotion is { IsFinal: false })
        {
            yield return $"The school head must decide. {promotion.Reason}";
        }

        foreach (string warning in absence?.Warnings ?? [])
        {
            yield return warning;
        }
    }
}
