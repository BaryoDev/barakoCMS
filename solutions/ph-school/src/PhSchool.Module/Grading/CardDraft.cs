using System.Text.RegularExpressions;
using PhSchool.Module.Features;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>What every card of one request has in common.</summary>
internal sealed record CardHeading(School School, string? SchoolHead, int ThroughTerm, string? Comment);

/// <summary>How the year ended for a learner who is graded with numbers.</summary>
/// <param name="Outcome">Null while something is open.</param>
/// <param name="Reasons">Why it is what it is, or what is open.</param>
internal sealed record YearResult(PromotionOutcome? Outcome, IReadOnlyList<string> Reasons);

/// <summary>Turns the records of one learner into a card. The rules work out everything that is printed.</summary>
internal sealed partial class CardDraft(GradeSheet sheet, CardHeading heading, Learner learner, Guid enrolment, CardRecord recorded)
{
    private readonly GradingPolicy _policy = sheet.Policy.Value;
    private readonly List<(string Area, IReadOnlyList<SheetClass> Classes, bool HasParts)> _areas = [.. sheet.Areas(enrolment).Where(a => !sheet.IsLeftOut(a.Classes, enrolment))];
    private readonly Unsettled _open = new(sheet, enrolment, recorded);

    private bool IsYearEnd => heading.ThroughTerm == _policy.Terms.Value;

    public MadeCard Make()
    {
        var card = _areas.Select(a => GradeSheet.PartsProblem(a.Area, a.Classes)).FirstOrDefault(p => p is not null) is { } problem ? Answer<ReportCard>.Refused(problem)
            : sheet.IsDescriptive ? Descriptive()
            : Settled().Card;
        return new MadeCard(card, 
        [
            .. AboutGrades(), .. recorded.AttendanceNotes.Where(n => n.Term <= heading.ThroughTerm).Select(n => n.Message),
            .. card.IsGiven ? card.Value.StaffNotes.Select(WithoutRuleName) : [],
        ]);
    }

    /// <summary>What the end of the year came to, for whoever asks without printing a card.</summary>
    public YearResult Result()
    {
        if (sheet.IsDescriptive)
        {
            return DescriptiveResult();
        }

        var (card, unsettled) = Settled();
        if (!card.IsGiven || unsettled.Count > 0)
        {
            return new YearResult(null, card.IsGiven ? unsettled : card.Reasons);
        }

        return card.Value.PromotionResult switch
        {
            null => new YearResult(null, card.Value.Notes),
            { IsFinal: true } promotion => new YearResult(promotion.Outcome, [promotion.Reason]),
            { } promotion => new YearResult(recorded.Decisions.OnPromotion?.Outcome, [recorded.Decisions.OnPromotion is null ? promotion.Reason : "The school head decided it."]),
        };
    }

    /// <summary>With ratings only the school head keeps a learner back, so without a word from the head nothing is said to have been decided.</summary>
    private YearResult DescriptiveResult()
    {
        List<string> open = [.. _open.AboutAbsences(), .. _open.AboutRetention()];
        return recorded.Decisions.OnRetention is { } decision && open.Count == 0
            ? new YearResult(decision.Retain ? PromotionOutcome.Retained : PromotionOutcome.Promoted, ["The school head decided it."])
            : new YearResult(null, open);
    }

    /// <summary>Why a decision about the promotion has nothing to decide, or null.</summary>
    public string? PromotionProblem() => Numerical(recorded.Decisions.OnPromotion) is { IsGiven: false } refused ? string.Join(" ", refused.Reasons) : null;

    /// <summary>
    /// A remark that leaves out something the school recorded would tell the family what the school did not decide,
    /// so it stays blank.
    /// </summary>
    private (Answer<ReportCard> Card, IReadOnlyList<string> Unsettled) Settled()
    {
        var decision = IsYearEnd ? recorded.Decisions.OnPromotion : null;
        var card = Numerical(decision);
        List<string> unsettled = IsYearEnd ? [.. _open.AboutAbsences(), .. _open.AboutRemedials()] : [];
        if (!card.IsGiven && decision is not null && Numerical(null) is { IsGiven: true } without)
        {
            unsettled.Add($"The school head's decision of {decision.DecidedOn.InWords()} about the promotion is not used. {string.Join(" ", card.Reasons)} The school head can cancel it.");
            card = without;
        }

        if (!card.IsGiven)
        {
            return (card, unsettled);
        }

        var missing = IsYearEnd && card.Value is { PromotionResult: null, AverageResult: not null } ? _open.WaitsForRemedials() : null;
        if (unsettled.Count == 0 && missing is null)
        {
            return (Explained(card.Value), unsettled);
        }

        return (Answer<ReportCard>.Given(card.Value with
        {
            Remark = string.Empty,
            PromotionResult = null,
            Notes = [.. card.Value.Notes, missing ?? "Remark: blank until the school has settled it."],
            StaffNotes = [.. card.Value.StaffNotes, .. unsettled.Select(u => $"{u} The remark is blank until then."), .. missing is null ? [] : new[] { missing }],
        }), unsettled);
    }

    /// <summary>Retained beside rows that say Passed needs a word.</summary>
    private Answer<ReportCard> Explained(ReportCard card) =>
        IsYearEnd && _open.Absence() is { NoCredit: true } && card.PromotionResult is { } promotion
            ? Answer<ReportCard>.Given(card with
            {
                Notes = [.. card.Notes, "Remark: the school gave no credit for this year because of absences, also for the learning areas that were passed."],
                StaffNotes = [.. card.StaffNotes, promotion.Reason],
            })
            : Answer<ReportCard>.Given(card);

    private Answer<ReportCard> Numerical(SchoolHeadDecision? decision)
    {
        var lines = _areas.SelectMany(a => a.HasParts
            ? [Whole(a.Area, a.Classes, []), .. a.Classes.Select(c => new GradeLine(c.Area, sheet.MarksOf(c, enrolment), IsPart: true))]
            : a.Classes.Select(c => Whole(c.Area, a.Classes, sheet.MarksOf(c, enrolment))));
        return ReportCards.Numerical(_policy, new NumericalCardInput(
            heading.School, learner, sheet.Section, heading.ThroughTerm, [.. lines], recorded.Attendance, heading.SchoolHead, heading.Comment,
            // The rules refuse a card with a decision about absences that nobody has counted.
            IsYearEnd && _open.AttendanceIsComplete ? recorded.Decisions.OnAbsences : null, decision));
    }

    private GradeLine Whole(string area, IReadOnlyList<SheetClass> classes, IReadOnlyList<TermMark> marks) => new(area, marks)
    {
        Units = GradeSheet.UnitsOf(classes),
        TermsTaught = classes[0].TermsTaught,
        RemedialClassMark = IsYearEnd ? _open.RemedialOf(area) : null,
    };

    private Answer<ReportCard> Descriptive()
    {
        var card = ReportCards.Descriptive(_policy, new DescriptiveCardInput(
            heading.School, learner, sheet.Section, heading.ThroughTerm, [.. _areas.SelectMany(a => a.Classes).Select(Ratings)], recorded.Attendance, heading.SchoolHead,
            heading.Comment));
        if (!card.IsGiven || !IsYearEnd)
        {
            return card;
        }

        List<string> open = [.. _open.AboutAbsences(), .. _open.AboutRetention()];
        return Answer<ReportCard>.Given(card.Value with
        {
            Notes = open.Count == 0 && recorded.Decisions.OnRetention is { Retain: true }
                ? [.. card.Value.Notes, $"After it met the parents, the school recommends that the learner stays in {_policy.GradeLevel} for another year."]
                : card.Value.Notes,
            StaffNotes = [.. card.Value.StaffNotes, .. open],
        });
    }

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

    /// <summary>The rules end a sentence with the name of the open question, such as (reportCard.minimumGrade), which says nothing to a school.</summary>
    private static string WithoutRuleName(string note) => RuleName().Replace(note, string.Empty);

    [GeneratedRegex(@" \([a-zA-Z0-9]+(\.[a-zA-Z0-9]+)+\)")]
    private static partial Regex RuleName();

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
}
