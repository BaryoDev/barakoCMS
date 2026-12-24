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

    private Answer<ReportCard> Numerical()
    {
        var lines = _areas.SelectMany(a => a.HasParts
            ? [Whole(a.Area, a.Classes, []), .. a.Classes.Select(c => new GradeLine(c.Area, sheet.MarksOf(c, enrolment), IsPart: true))]
            : a.Classes.Select(c => Whole(c.Area, a.Classes, sheet.MarksOf(c, enrolment))));
        return ReportCards.Numerical(_policy, new NumericalCardInput(
            heading.School, learner, sheet.Section, heading.ThroughTerm, [.. lines], recorded.Attendance, heading.SchoolHead, heading.Comment,
            // The rules refuse a card with a decision about absences that nobody has counted.
            IsYearEnd && AttendanceIsComplete ? recorded.Decisions.OnAbsences : null, IsYearEnd ? recorded.Decisions.OnPromotion : null));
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
            .Select(term => term is null ? null : sheet.TermOf(taught, enrolment, term).Rating)
            .ToList();
        return new DescriptiveRecord(
            taught.Area, [.. ratings.Select(r => r?.Code)], sheet.YearEndRatingOf(taught, enrolment),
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
            var graded = _areas.SelectMany(a => a.Classes).Select(c => (c.Id, c.Area, Outcome: sheet.TermOf(c, enrolment, term))).ToList();
            var open = graded.Where(g => !g.Outcome.NeedsDecision && !sheet.StateOf(g.Outcome.From?.Class.Id ?? g.Id, term.Id).Locked).Select(g => g.Area).ToList();
            var undecided = graded.Where(g => g.Outcome.NeedsDecision).Select(g => g.Area).ToList();
            if (open.Count > 0)
            {
                yield return $"Term {term.Number} is not locked for {string.Join(", ", open)}, so what this card prints can still change.";
            }

            if (undecided.Count > 0)
            {
                yield return $"Term {term.Number} of {string.Join(", ", undecided)} waits for the school head, because the learner came from another section.";
            }
        }
    }

    private IEnumerable<string> AboutTheYear()
    {
        if (recorded.Decisions.OnAbsences is not null && !AttendanceIsComplete)
        {
            yield return "The school head's decision about absences is not used until the attendance of every term is complete.";
        }

        if (!sheet.IsDescriptive)
        {
            yield break;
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
