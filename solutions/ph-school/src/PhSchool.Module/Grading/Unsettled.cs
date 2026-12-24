using PhSchool.Module.Features;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Grading;

/// <summary>What people recorded about the end of a year that the grades or the attendance leave without use, and who can cancel it.</summary>
internal sealed class Unsettled(GradeSheet sheet, Guid enrolment, CardRecord recorded)
{
    private readonly GradingPolicy _policy = sheet.Policy.Value;
    private IReadOnlyList<YearEndFinal>? _finals;

    public bool AttendanceIsComplete => recorded.AttendanceNotes.Count == 0;

    private IReadOnlyList<YearEndFinal> Finals => _finals ??= [.. sheet.YearEndOf(enrolment).Areas.Where(a => a.Counts)];

    private List<string> Failed => [.. Finals.Where(a => a.Final is { IsGiven: true, Value.Passed: false }).Select(a => a.Area)];

    private int MostForRemedial => _policy.Numerical?.Promotion.MostFailedForRemedial.Value ?? 0;

    /// <summary>The mark of the Summer Remedial Class for an area, when it counts.</summary>
    public int? RemedialOf(string area) => recorded.Remedials.TryGetValue(area, out var entry) && RemedialProblem(entry.Area) is null ? entry.Mark : null;

    /// <summary>Why a mark of the Summer Remedial Class has no use for this learning area, or null.</summary>
    public string? RemedialProblem(string area) =>
        Finals.FirstOrDefault(a => string.Equals(a.Area, area, StringComparison.OrdinalIgnoreCase)) switch
        {
            null => $"{area} is not a whole learning area of this learner.",
            { Final: { IsGiven: true, Value.Passed: true } } => $"The learner passed {area}, so it has no mark of the Summer Remedial Class.",
            _ when Failed.Count > MostForRemedial => $"{Failed.Count} learning areas failed, and the Summer Remedial Class is for at most {MostForRemedial}.",
            _ => null,
        };

    public IEnumerable<string> AboutRemedials() =>
        from entry in recorded.Remedials.Values
        let problem = RemedialProblem(entry.Area)
        where problem is not null
        select $"The Summer Remedial Class mark {entry.Mark} of {entry.CompletedOn.InWords()} for {entry.Area} is not used. {problem} The registrar can cancel it.";

    /// <summary>What a remark waits for when the remedial class is over for one area and not for another, or null.</summary>
    public string? WaitsForRemedials() =>
        Failed.Where(area => RemedialOf(area) is null).ToList() is { Count: > 0 } waiting && Failed.Exists(area => RemedialOf(area) is not null)
            ? $"Remark: blank until {string.Join(" and ", waiting)} has a mark of the Summer Remedial Class too."
            : null;

    /// <summary>Why the absences leave the end of the year open.</summary>
    public IEnumerable<string> AboutAbsences()
    {
        var decision = recorded.Decisions.OnAbsences;
        if (AttendanceIsComplete)
        {
            if (decision is not null && Absence() is { OverLimit: false })
            {
                yield return $"The school head's decision of {decision.DecidedOn.InWords()} about absences is not used, because the learner is not over the limit. The school head can cancel it.";
            }

            yield break;
        }

        if (decision is not null)
        {
            yield return $"The school head's decision of {decision.DecidedOn.InWords()} about absences is not used until the attendance of every term is complete.";
        }

        if (recorded.ClassDays is { } days && Absences.Check(_policy, days, recorded.Absent) is { IsGiven: true, Value.OverLimit: true })
        {
            yield return $"The learner is marked absent on {recorded.Absent} of {days} class days, which is over the limit whatever the days without a mark are.";
        }
    }

    /// <summary>Why the school head's decision about staying in the grade level is not used, or that there is none.</summary>
    public IEnumerable<string> AboutRetention()
    {
        if (recorded.Decisions.OnRetention is not { } decision)
        {
            return ["The school head has not recorded whether this learner stays in the grade level. Without that the learner goes on."];
        }

        var problems = RetentionProblems(decision);
        return problems.Count == 0 ? [] : [$"The school head's decision about staying in the grade level is not used. {string.Join(" ", problems)}"];
    }

    public IReadOnlyList<string> RetentionProblems(KeyStageOneDecision decision) => KeyStageOne.Problems(_policy, decision, Absence());

    /// <summary>The check of the absences, or null while a class day has no mark.</summary>
    public AbsenceResult? Absence()
    {
        var checkedAbsences = AttendanceIsComplete
            ? Absences.Check(_policy, recorded.Attendance.Sum(t => t.ClassDays!.Value), recorded.Attendance.Sum(t => t.Absent!.Value), recorded.Decisions.OnAbsences)
            : null;
        return checkedAbsences is { IsGiven: true } ? checkedAbsences.Value : null;
    }
}
