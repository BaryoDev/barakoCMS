using PhSchool.Module.Grading;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Awards.List;

/// <summary>Puts one grade level to the rules of the awards, everybody in it who is still in the school.</summary>
internal sealed class AwardRound(IReadOnlyList<GradeSheet> sheets, Answer<GradingPolicy> policy, IReadOnlyDictionary<Guid, bool> derogatory, IReadOnlyDictionary<Guid, YearResult> results)
{
    private sealed record Candidate(AwardLearner Learner, YearEnd Year);

    public Response Answer(string schoolYear, int gradeLevel, IReadOnlyList<string> notes)
    {
        if (!policy.IsGiven || policy.Value.Numerical is null)
        {
            return new Response(schoolYear, gradeLevel, 0, [.. notes, .. policy.IsGiven ? [NoAward(policy.Value)] : policy.Reasons], [], [], [], [], []);
        }

        var candidates = sheets
            .SelectMany(s => s.Members.Select(m => (Sheet: s, Member: m)))
            .Where(m => m.Member.Enrolment.Status is EnrolmentStatus.Enrolled or EnrolmentStatus.Completed)
            .OrderBy(m => PersonNames.Display(m.Member.Learner), FilipinoNameOrder.Instance)
            .ThenBy(m => m.Member.Enrolment.Id, StringComparer.Ordinal)
            .Select(m => new Candidate(
                new AwardLearner(Guid.Parse(m.Member.Enrolment.Id), PersonNames.Display(m.Member.Learner), m.Sheet.Section.Name),
                m.Sheet.YearEndOf(Guid.Parse(m.Member.Enrolment.Id))))
            .ToList();
        var results = candidates.Select(c => (c.Learner, Result: ResultOf(c))).ToList();
        var decided = results.Where(r => r.Result.IsGiven).ToList();
        return new Response(
            schoolYear, gradeLevel, candidates.Count, [.. notes, .. decided.Any(r => r.Result.Value.SchoolChooses) ? new[] { SchoolChooses } : []],
            [.. decided.Where(r => r.Result.Value.Qualifies).Select(r => r.Learner)],
            [.. results.Where(r => !r.Result.IsGiven).Select(r => new AwardReasons(r.Learner, r.Result.Reasons))],
            [.. decided.Where(r => !r.Result.Value.Qualifies).Select(r => new AwardReasons(r.Learner, r.Result.Value.Reasons))],
            [.. decided.Where(r => r.Result.Value.CouldDiffer).Select(r => r.Learner)],
            [.. Areas(candidates)]);
    }

    private const string SchoolChooses = "This grade level gets the award only when the school gives it there.";

    private static string NoAward(GradingPolicy policy) => $"{policy.GradeLevel} in school year {policy.SchoolYear} has no academic award.";

    private Answer<AwardResult> ResultOf(Candidate candidate)
    {
        var finals = candidate.Year.Areas.Where(a => a.Counts).ToList();
        if (!candidate.Year.Average.IsGiven || finals.Exists(f => !f.Final.IsGiven))
        {
            List<string> why = [.. candidate.Year.Average.Reasons, .. finals.Where(f => !f.Final.IsGiven).SelectMany(f => f.Final.Reasons.Select(r => $"{f.Area}: {r}"))];
            return Answer<AwardResult>.Held([.. why.Distinct()]);
        }

        var year = results[candidate.Learner.EnrolmentId];
        if (year.Outcome is null)
        {
            return Answer<AwardResult>.Held([.. year.Reasons]);
        }

        if (year.Outcome == PromotionOutcome.Retained)
        {
            return Answer<AwardResult>.Given(new AwardResult(false, false, [$"The learner is retained. {string.Join(" ", year.Reasons)}"], false));
        }

        return Rules.Grading.Awards.AcademicExcellence(policy.Value, AwardCandidate.From(
            candidate.Learner.DisplayName, candidate.Year.Average.Value, [.. finals.Select(f => f.Final.Value)],
            derogatory.TryGetValue(candidate.Learner.EnrolmentId, out var record) ? record : null));
    }

    private bool IsRetained(AwardLearner learner) => results[learner.EnrolmentId].Outcome == PromotionOutcome.Retained;

    /// <summary>The rules know a learner by a name, and two can have the same one, so here they are named by their enrolment.</summary>
    private IEnumerable<AreaAward> Areas(List<Candidate> candidates)
    {
        var graded = candidates.SelectMany(c => c.Year.Areas.Where(a => a.Counts).Select(a => (a.Area, c.Learner, a.Final)));
        // Who is retained or has no credit gets no award, and leaves the highest grade to the next one.
        foreach (var area in graded.Where(a => !IsRetained(a.Learner)).GroupBy(a => a.Area, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var missing = area.Where(a => !a.Final.IsGiven).Select(a => $"{a.Learner.DisplayName} of {a.Learner.Section} has no final grade yet.").ToList();
            var answer = Rules.Grading.Awards.InLearningArea(
                policy.Value, [.. area.Select(a => new AreaGrade(a.Learner.EnrolmentId.ToString(), a.Final.IsGiven ? a.Final.Value.Grade : null))]);
            var first = answer.IsGiven ? area.Select(a => a.Learner).Where(l => answer.Value.Contains(l.EnrolmentId.ToString())).ToList() : [];
            missing.AddRange(first.Where(l => results[l.EnrolmentId].Outcome is null)
                .Select(l => $"{l.DisplayName} of {l.Section} has the highest final grade, and it is not settled yet how the year ended for them."));
            var highest = answer.IsGiven && answer.Value.Count > 0 ? area.Max(a => a.Final.Value.Grade) : (int?)null;
            yield return new AreaAward(
                area.Key, highest, missing.Count > 0 ? [] : first,
                missing.Count > 0 ? missing : answer.Reasons);
        }
    }
}
