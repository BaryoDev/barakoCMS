using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>What every card of one request has in common.</summary>
internal sealed record CardHeading(School School, string? SchoolHead, int ThroughTerm, string? Comment);

/// <summary>Turns the records of one learner into a card. The rules work out everything that is printed.</summary>
internal sealed class CardDraft(GradeSheet sheet, CardHeading heading, Learner learner, Guid enrolment, CardRecord recorded)
{
    private readonly GradingPolicy _policy = sheet.Policy.Value;
    private readonly List<(string Area, IReadOnlyList<SheetClass> Classes, bool HasParts)> _areas = [.. sheet.Areas(enrolment).Where(a => !sheet.IsLeftOut(a.Classes, enrolment))];

    private bool IsYearEnd => heading.ThroughTerm == _policy.Terms.Value;

    private bool AttendanceIsComplete => recorded.AttendanceNotes.Count == 0;

    public MadeCard Make()
    {
        var card = _areas.Select(a => GradeSheet.PartsProblem(a.Area, a.Classes)).FirstOrDefault(p => p is not null) is { } problem ? Answer<ReportCard>.Refused(problem)
            : sheet.IsDescriptive ? Descriptive()
            : Numerical();
        return new MadeCard(card, [.. AboutGrades(), .. recorded.AttendanceNotes, .. IsYearEnd ? AboutTheYear() : [], .. card.IsGiven ? card.Value.StaffNotes : []]);
    }

    /// <summary>A remark that leaves out something the school recorded would tell the family what the school did not decide, so it stays blank.</summary>
    private Answer<ReportCard> Numerical()
    {
        var decision = IsYearEnd ? recorded.Decisions.OnPromotion : null;
        var card = Numerical(decision);
        List<string> unsettled = IsYearEnd ? [.. AboutAbsences()] : [];
        if (!card.IsGiven && decision is not null && Numerical(null) is { IsGiven: true } without)
        {
            unsettled.Add($"The school head's decision about the promotion is not used. {string.Join(" ", card.Reasons)}");
            card = without;
        }

        return !card.IsGiven || unsettled.Count == 0
            ? card
            : Answer<ReportCard>.Given(card.Value with
            {
                Remark = string.Empty,
                PromotionResult = null,
                Notes = [.. card.Value.Notes, "Remark: blank until the school has settled it."],
                StaffNotes = [.. card.Value.StaffNotes, .. unsettled.Select(u => $"{u} The remark is blank until then.")],
            });
    }

    private Answer<ReportCard> Numerical(SchoolHeadDecision? decision)
    {
        var lines = _areas.SelectMany(a => a.HasParts
            ? [Whole(a.Area, a.Classes, []), .. a.Classes.Select(c => new GradeLine(c.Area, sheet.MarksOf(c, enrolment), IsPart: true))]
            : a.Classes.Select(c => Whole(c.Area, a.Classes, sheet.MarksOf(c, enrolment))));
        return ReportCards.Numerical(_policy, new NumericalCardInput(
            heading.School, learner, sheet.Section, heading.ThroughTerm, [.. lines], recorded.Attendance, heading.SchoolHead, heading.Comment,
            // The rules refuse a card with a decision about absences that nobody has counted.
            IsYearEnd && AttendanceIsComplete ? recorded.Decisions.OnAbsences : null, decision));
    }

    private GradeLine Whole(string area, IReadOnlyList<SheetClass> classes, IReadOnlyList<TermMark> marks) => new(area, marks)
    {
        Units = GradeSheet.UnitsOf(classes),
        TermsTaught = classes[0].TermsTaught,
        RemedialClassMark = IsYearEnd && recorded.Remedials.TryGetValue(area, out var mark) ? mark : null,
    };

    private Answer<ReportCard> Descriptive() => ReportCards.Descriptive(_policy, new DescriptiveCardInput(
        heading.School, learner, sheet.Section, heading.ThroughTerm, [.. _areas.SelectMany(a => a.Classes).Select(Ratings)], recorded.Attendance, heading.SchoolHead,
        heading.Comment));

    private DescriptiveRecord Ratings(SheetClass taught)
    {
        var ratings = Enumerable.Range(1, _policy.Terms.Value)
            .Select(number => sheet.Terms.FirstOrDefault(t => t.Number == number))
            .Select(term => term is null ? null : sheet.TermOf(taught, enrolment, term))
            .Select(outcome => outcome is { IsLocked: true } ? outcome.Rating : null)
            .ToList();
        return new DescriptiveRecord(
            taught.Area, [.. ratings.Select(r => r?.Code)], sheet.TermOf(taught, enrolment, sheet.Terms[^1]).IsLocked ? sheet.YearEndRatingOf(taught, enrolment) : null,
            ratings.Take(heading.ThroughTerm).LastOrDefault(r => r?.Narrative is not null)?.Narrative);
    }

    private IEnumerable<string> AboutGrades()
    {
        if (!sheet.AdoptionRecorded)
        {
            yield return GradeSheet.NoAdoption;
        }

        foreach (var term in sheet.Terms.Where(t => t.Number <= heading.ThroughTerm))
        {
            var graded = _areas.SelectMany(a => a.Classes).Where(c => c.TermsTaught?.Contains(term.Number) != false).Select(c => (c.Id, c.Area, Outcome: sheet.TermOf(c, enrolment, term))).ToList();
            var open = graded.Where(g => !g.Outcome.NeedsDecision && !g.Outcome.IsLocked).Select(g => g.Area).ToList();
            var undecided = graded.Where(g => g.Outcome.NeedsDecision).Select(g => g.Area).ToList();
            if (open.Count > 0)
            {
                yield return $"Term {term.Number} is not locked for {string.Join(", ", open)}, so no grade of it is on this card.";
            }

            if (undecided.Count > 0)
            {
                yield return $"Term {term.Number} of {string.Join(", ", undecided)} waits for the school head, because the learner came from another section.";
            }

            foreach (var changed in graded.Where(g => g.Outcome.ChangedSince is not null))
            {
                yield return $"{changed.Area}, term {term.Number}: {changed.Outcome.ChangedSince}";
            }
        }
    }

    /// <summary>Why the absences leave the end of the year open.</summary>
    private IEnumerable<string> AboutAbsences()
    {
        if (AttendanceIsComplete)
        {
            if (recorded.Decisions.OnAbsences is not null && Absence() is { OverLimit: false })
            {
                yield return "The school head's decision about absences is not used, because the learner is not over the limit. The school head cancels it, or the attendance is put right.";
            }

            yield break;
        }

        if (recorded.Decisions.OnAbsences is not null)
        {
            yield return "The school head's decision about absences is not used until the attendance of every term is complete.";
        }

        if (recorded.ClassDays is { } days && Absences.Check(_policy, days, recorded.Absent) is { IsGiven: true, Value.OverLimit: true })
        {
            yield return $"The learner is marked absent on {recorded.Absent} of {days} class days, which is over the limit whatever the days without a mark are.";
        }
    }

    private IEnumerable<string> AboutTheYear()
    {
        if (!sheet.IsDescriptive)
        {
            yield break;
        }

        foreach (var open in AboutAbsences())
        {
            yield return open;
        }

        if (recorded.Decisions.OnRetention is not { } decision)
        {
            yield return "The school head has not recorded whether this learner stays in the grade level. Without that the learner goes on.";
            yield break;
        }

        foreach (var problem in KeyStageOne.Problems(_policy, decision, Absence()))
        {
            yield return problem;
        }
    }

    private AbsenceResult? Absence()
    {
        var checkedAbsences = AttendanceIsComplete
            ? Absences.Check(_policy, recorded.Attendance.Sum(t => t.ClassDays!.Value), recorded.Attendance.Sum(t => t.Absent!.Value), recorded.Decisions.OnAbsences)
            : null;
        return checkedAbsences is { IsGiven: true } ? checkedAbsences.Value : null;
    }
}
