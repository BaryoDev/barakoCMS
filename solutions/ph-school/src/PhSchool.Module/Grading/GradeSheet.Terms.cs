using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>How a term grade is found, also for a learner who has records in more than one class of the same learning area.</summary>
internal sealed partial class GradeSheet
{
    /// <summary>What one class has about one enrolment. What was given outside the two days and has no score was never the learner's to do.</summary>
    private sealed record Part(SheetClass Class, Guid Enrolment, DateOnly? From = null, DateOnly? Until = null)
    {
        public bool IsTheirs(DateOnly givenOn) => (From is null || givenOn >= From) && (Until is null || givenOn < Until);
    }

    private IReadOnlyDictionary<Guid, DateOnly>? _goneOn;

    private IReadOnlyDictionary<Guid, DateOnly> GoneOn =>
        _goneOn ??= Members.Concat(Moved).Where(m => m.GoneOn is not null).ToDictionary(m => Guid.Parse(m.Enrolment.Id), m => m.GoneOn!.Value);

    /// <summary>
    /// The term grade of a learner. A grade locked in the class the learner was in before counts here too. Records of
    /// a term that was not locked there hold the grade until the head has decided which of them count.
    /// </summary>
    public TermOutcome TermOf(SheetClass taught, Guid enrolment, SheetTerm term)
    {
        var before = EarlierIn(taught, enrolment, term);
        var isTaughtHere = Classes.Any(c => c.Id == taught.Id);
        if (!Policy.IsGiven || (before.Count == 0 && isTaughtHere))
        {
            return OfClass(taught, enrolment, term);
        }

        if (before.Count == 0)
        {
            var left = Earlier[enrolment].First(e => e.Class.Id == taught.Id);
            return None(term.Number, AnswerState.Held, [$"{taught.Area} was taught in {left.Section}, which the learner left{On(left)}, and is not taught in {Section.Name}."]);
        }

        return Decisions.GetValueOrDefault((taught.Id, term.Id, enrolment)) is { } decision
            ? Decided(decision, taught, enrolment, before, term) with { Decision = decision }
            : Brought(before, term) ?? Undecided(before, term);
    }

    /// <summary>What would count for a learner who moved if nobody decided anything.</summary>
    public TermOutcome WithoutDecision(SheetClass taught, Guid enrolment, SheetTerm term)
    {
        var before = EarlierIn(taught, enrolment, term);
        return Brought(before, term) ?? Undecided(before, term);
    }

    /// <summary>Everything the learner has in earlier classes of this learning area for a term.</summary>
    public IReadOnlyList<EarlierRecord> EarlierIn(SheetClass taught, Guid enrolment, SheetTerm term) =>
        [.. Earlier[enrolment].Where(e => e.Class.TeachesSameAs(taught) && HasRecords(e, term))];

    /// <summary>What an earlier class by itself gives, whether it counts or not.</summary>
    public TermOutcome OfEarlier(EarlierRecord record, SheetTerm term) => WorkOut(record.Class, term, [new Part(record.Class, record.Enrolment, Until: record.GoneOn)]);

    /// <summary>What this class by itself gives.</summary>
    public TermOutcome OfClass(SheetClass taught, Guid enrolment, SheetTerm term) =>
        WorkOut(taught, term, [new Part(taught, enrolment, Until: GoneOn.TryGetValue(enrolment, out var gone) ? gone : null)]);

    /// <summary>The assessments of an earlier class that were the learner's, with what is recorded for each.</summary>
    public IReadOnlyList<(SheetItem Item, RawScore Score)> ScoresIn(EarlierRecord record, SheetTerm term) =>
        [.. ItemsOf(new Part(record.Class, record.Enrolment, Until: record.GoneOn), term).Select(i => (i, ScoreOf(i, record.Enrolment)))];

    /// <summary>Learning areas the learner was graded in before and that this section does not teach. The latest class of each stands for it.</summary>
    public List<SheetClass> NotTaughtHere(Guid enrolment)
    {
        var found = new List<SheetClass>();
        foreach (var record in Earlier[enrolment].Where(e => !Classes.Concat(found).Any(c => c.TeachesSameAs(e.Class))))
        {
            found.Add(record.Class);
        }

        return found;
    }

    /// <summary>
    /// The year-end rating of a learner. One given in the class the learner was in before counts when that class
    /// locked the last term, and none counts when two of them did.
    /// </summary>
    public string? YearEndRatingOf(SheetClass taught, Guid enrolment)
    {
        if (Classes.Any(c => c.Id == taught.Id) && YearEndRatings.GetValueOrDefault((taught.Id, enrolment)) is { } own)
        {
            return own;
        }

        List<string> before =
        [
            .. Earlier[enrolment].Where(e => e.Class.TeachesSameAs(taught) && StateOf(e.Class.Id, Terms[^1].Id).Locked)
                .Select(e => YearEndRatings.GetValueOrDefault((e.Class.Id, e.Enrolment))).OfType<string>(),
        ];
        return before is [var only] ? only : null;
    }

    /// <summary>Whether the head decided that nothing the learner did in an area this section does not teach is counted.</summary>
    public bool IsLeftOut(IReadOnlyList<SheetClass> area, Guid enrolment) => area.All(c => IsLeftOut(c, enrolment));

    private bool IsLeftOut(SheetClass taught, Guid enrolment)
    {
        var terms = Terms.Where(t => EarlierIn(taught, enrolment, t).Count > 0).ToList();
        return !Classes.Any(c => c.Id == taught.Id) && terms.Count > 0
            && terms.All(t => Decisions.GetValueOrDefault((taught.Id, t.Id, enrolment)) is { Choice: MovedTermChoice.NotCounted });
    }

    private bool HasRecords(EarlierRecord e, SheetTerm term) =>
        Outside.ContainsKey((e.Class.Id, term.Id, e.Enrolment)) || Ratings.ContainsKey((e.Class.Id, term.Id, e.Enrolment))
        || Items[(e.Class.Id, term.Id)].Any(i => IsAnswered(i, e.Enrolment));

    private bool IsAnswered(SheetItem item, Guid enrolment) => Scores.ContainsKey((item.Id, enrolment)) || Excuses.ContainsKey((item.Id, enrolment));

    /// <summary>The one locked grade among the earlier classes, or null when there is none or more than one.</summary>
    private TermOutcome? Brought(IReadOnlyList<EarlierRecord> before, SheetTerm term)
    {
        var locked = before.Where(e => StateOf(e.Class.Id, term.Id).Locked).Select(e => OfEarlier(e, term) with { From = e }).Where(o => o.HasMark).ToList();
        return locked is [var only] ? only : null;
    }

    private TermOutcome Undecided(IReadOnlyList<EarlierRecord> before, SheetTerm term) => None(
        term.Number, AnswerState.Held,
        [
            .. before.Select(e => StateOf(e.Class.Id, term.Id).Locked
                ? OfEarlier(e, term).HasMark
                    ? $"{e.Section}, which the learner left{On(e)}, locked a grade for this term, and so did another section."
                    : $"The learner has scores for this term in {e.Section}, which they left{On(e)}, and it was locked there without a grade for them."
                : $"The learner has scores for this term in {e.Section}, which they left{On(e)}, and it is not locked there."),
            "The school head decides which scores count.",
        ]) with { NeedsDecision = true };

    private TermOutcome Decided(MovedTermDecision decision, SheetClass taught, Guid enrolment, IReadOnlyList<EarlierRecord> before, SheetTerm term)
    {
        switch (decision.Choice)
        {
            case MovedTermChoice.ThisSection:
                return OfClass(taught, enrolment, term);
            case MovedTermChoice.EarlierSection when before.FirstOrDefault(e => e.Class.Id == decision.FromClass) is { } chosen:
                return OfEarlier(chosen, term) with { From = chosen };
            case MovedTermChoice.BothSections:
                var came = before.Max(e => e.GoneOn);
                return WorkOut(taught, term, [new Part(taught, enrolment, came), .. before.Select(e => new Part(e.Class, e.Enrolment, Until: e.GoneOn))]);
            case MovedTermChoice.NotCounted:
                return None(term.Number, AnswerState.Refused, ["The school head decided that it does not count."]);
            default:
                return Undecided(before, term);
        }
    }

    private static string On(EarlierRecord e) => e.GoneOn is { } on ? $" on {on:yyyy-MM-dd}" : string.Empty;

    private TermOutcome WorkOut(SheetClass taught, SheetTerm term, IReadOnlyList<Part> parts)
    {
        if (!Policy.IsGiven)
        {
            return None(term.Number, Policy.State, Policy.Reasons);
        }

        if (Policy.Value.Descriptive is not null)
        {
            var rating = parts is [var rated] ? Ratings.GetValueOrDefault((rated.Class.Id, term.Id, rated.Enrolment)) : null;
            return None(term.Number, AnswerState.Refused, [TermGrading.NotNumerical(Policy.Value)]) with { Rating = rating };
        }

        if (parts.Any(p => Outside.ContainsKey((p.Class.Id, term.Id, p.Enrolment))))
        {
            return OutsideOf(term, parts);
        }

        if (taught.Group is not { } group)
        {
            return None(
                term.Number, AnswerState.Refused,
                [$"Which weights {taught.Area} uses is not known from its name. Set 'WeightGroup' on the class."]);
        }

        var asked = parts.SelectMany(p => ItemsOf(p, term).Select(i => (Item: i, p.Enrolment))).ToList();
        if (RecordProblem([.. asked.Select(a => a.Item)]) is { } problem)
        {
            return None(term.Number, AnswerState.Refused, [problem]);
        }

        var result = TermGrading.FromScores(Policy.Value, group, ScoresOf(asked));
        return new TermOutcome(TermMark.From(term.Number, result), result.State, result.Reasons, result);
    }

    private TermOutcome OutsideOf(SheetTerm term, IReadOnlyList<Part> parts)
    {
        if (parts is not [var one])
        {
            return None(term.Number, AnswerState.Refused, ["A grade from another school cannot be put together with scores. Decide which of them counts."]);
        }

        var brought = Outside[(one.Class.Id, term.Id, one.Enrolment)];
        var mark = TermMark.From(new OutsideGrade(brought.School, term.Number, brought.Grade, brought.Evidence));
        return new TermOutcome(mark, mark.Grade is null ? AnswerState.Refused : AnswerState.Given, mark.Grade is null ? ["The grade from another school cannot be used as it is written."] : []);
    }

    private IEnumerable<SheetItem> ItemsOf(Part part, SheetTerm term) =>
        Items[(part.Class.Id, term.Id)].Where(i => part.IsTheirs(i.GivenOn) || IsAnswered(i, part.Enrolment));

    /// <summary>What an assessment entered before these were checked can still get wrong. Left out in silence, it would change every grade.</summary>
    private static string? RecordProblem(IReadOnlyList<SheetItem> items) =>
        items.FirstOrDefault(i => !AssessmentComponents.All.Contains(i.Component)) is { } unknown
            ? $"'{unknown.Title}' counts for '{unknown.Component}', which is not one of {string.Join(", ", AssessmentComponents.All)}."
            : items.Where(i => AssessmentComponents.IsExam(i.Component)).GroupBy(i => i.Component).FirstOrDefault(g => g.Count() > 1) is { } twice
                ? $"The class has {twice.Count()} of {twice.Key} for this term, and a term has one."
                : null;

    private TermScores ScoresOf(IEnumerable<(SheetItem Item, Guid Enrolment)> asked)
    {
        var given = asked.ToLookup(a => a.Item.Component, a => ScoreOf(a.Item, a.Enrolment));
        RawScore? One(string component) => given[component].FirstOrDefault();
        return new TermScores(
            [.. given[AssessmentComponents.Written]], [.. given[AssessmentComponents.Performance]],
            One(AssessmentComponents.FirstSummative), One(AssessmentComponents.SecondSummative), One(AssessmentComponents.TermExam));
    }

    private RawScore ScoreOf(SheetItem item, Guid enrolment) =>
        Excuses.TryGetValue((item.Id, enrolment), out var excuse) ? RawScore.Excused(item.Highest, excuse.Reason, excuse.ApprovedBy.ToString())
        : Scores.TryGetValue((item.Id, enrolment), out var points) ? RawScore.Recorded(points, item.Highest)
        : RawScore.Blank(item.Highest);

    private static TermOutcome None(int term, AnswerState state, IReadOnlyList<string> reasons) =>
        new(new TermMark(term, null, string.Join(" ", reasons)), state, reasons);
}
