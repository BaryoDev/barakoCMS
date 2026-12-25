using PhSchool.Module.Features;
using PhSchool.Module.Forms;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>How a term grade is found, also for a learner who has records in more than one class of the same learning area.</summary>
internal sealed partial class GradeSheet
{
    /// <summary>What one class has about one enrolment. What was given while the learner was not there and has no score was never theirs to do.</summary>
    /// <param name="Class">The class.</param>
    /// <param name="Enrolment">The enrolment.</param>
    /// <param name="Stays">When the learner was in the section of the class.</param>
    /// <param name="GoneOn">The first day they were not there any more, for when no stay is recorded.</param>
    private sealed record Part(SheetClass Class, Guid Enrolment, IReadOnlyList<SectionStay> Stays, DateOnly? GoneOn)
    {
        /// <summary>Set for a learner who left the school and came back, because another enrolment has the time before.</summary>
        public DateOnly? BackOn { get; init; }

        public bool IsTheirs(DateOnly givenOn) =>
            (BackOn is null || givenOn >= BackOn) && (Stays.Count == 0 ? GoneOn is null || givenOn < GoneOn : Stays.Any(s => s.Covers(givenOn)));

        public static Part Of(EarlierRecord record) => new(record.Class, record.Enrolment, record.Stays, record.GoneOn);
    }

    private IReadOnlyDictionary<Guid, SectionMember>? _listed;

    private IReadOnlyDictionary<Guid, SectionMember> Listed => _listed ??= Members.Concat(Moved).ToDictionary(m => Guid.Parse(m.Enrolment.Id));

    private Part PartOf(SheetClass taught, Guid enrolment) =>
        Listed.TryGetValue(enrolment, out var member) ? new Part(taught, enrolment, member.Stays, member.GoneOn) : new Part(taught, enrolment, [], null);

    /// <summary>
    /// The term grade of a learner. A grade locked in the class the learner was in before counts here too. Records of
    /// a term that was not locked there hold the grade until the head has decided which of them count.
    /// </summary>
    public TermOutcome TermOf(SheetClass taught, Guid enrolment, SheetTerm term)
    {
        var today = Today(taught, enrolment, term);
        return KeptHere(taught, enrolment, term) is { } kept
            ? kept.Outcome.Kept(today, Classes.Any(c => c.Id == taught.Id) ? $"{taught.Area} in {Section.Name}" : $"a class of {Section.Name}")
            : today with { IsLocked = StateOf(today.From?.ClassId ?? taught.Id, term.Id).Locked };
    }

    /// <summary>
    /// What was kept for a learner of this section, also in a learning area that only an earlier section taught. For
    /// one who was away at the lock and came back, what they did in between is not in it.
    /// </summary>
    private KeptGrade? KeptHere(SheetClass taught, Guid enrolment, SheetTerm term) =>
        Classes.Any(c => c.Id == taught.Id) ? KeptBy(taught, enrolment, term) is { } own && !(own.WasAway && EarlierIn(taught, enrolment, term).Count > 0) ? own : null
        : IsClosed(term)
            ? Classes.Select(c => Locked.GetValueOrDefault((c.Id, term.Id))).Where(l => l?.Elsewhere is not null).MaxBy(l => l!.At, StringComparer.Ordinal)
                ?.Elsewhere!.FirstOrDefault(k => k.Class == taught.Id && k.Enrolment == enrolment)
        : null;

    private KeptGrade? KeptBy(SheetClass taught, Guid enrolment, SheetTerm term) => Locked.GetValueOrDefault((taught.Id, term.Id))?.Of(enrolment);

    /// <summary>What the records give now. A grade another class locked is taken as it was locked there.</summary>
    private TermOutcome Today(SheetClass taught, Guid enrolment, SheetTerm term)
    {
        var before = EarlierIn(taught, enrolment, term);
        var isTaughtHere = Classes.Any(c => c.Id == taught.Id);
        if (!Policy.IsGiven || (before.Count == 0 && isTaughtHere))
        {
            return Alone(taught, enrolment, term);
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
    public TermOutcome OfEarlier(EarlierRecord record, SheetTerm term)
    {
        var today = WorkOut(record.Class, term, [Part.Of(record)]);
        return KeptBy(record.Class, record.Enrolment, term) is { } kept ? Beside(kept.Outcome, today, $"{record.Class.Area} in {record.Section}") : today;
    }

    /// <summary>What this class by itself gives.</summary>
    public TermOutcome OfClass(SheetClass taught, Guid enrolment, SheetTerm term)
    {
        var today = Alone(taught, enrolment, term);
        return KeptBy(taught, enrolment, term) is { } kept ? Beside(kept.Outcome, today, $"{taught.Area} in {Section.Name}") : today;
    }

    /// <summary>One class alone cannot say what a grade that came from another one, or that the head decided on, would be today.</summary>
    private static TermOutcome Beside(TermOutcome kept, TermOutcome today, string lockedIn) => kept.Kept(kept.From is null && kept.Decision is null ? today : null, lockedIn);

    private TermOutcome Alone(SheetClass taught, Guid enrolment, SheetTerm term) =>
        WorkOut(taught, term, [PartOf(taught, enrolment)]);

    /// <summary>The assessments of an earlier class that were the learner's, with what is recorded for each.</summary>
    public IReadOnlyList<(SheetItem Item, RawScore Score)> ScoresIn(EarlierRecord record, SheetTerm term) =>
        [.. ItemsOf(Part.Of(record), term).Select(i => (i, ScoreOf(i, record.Enrolment)))];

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
        if (KeptHere(taught, enrolment, Terms[^1]) is { } kept)
        {
            return kept.YearEndRating;
        }

        if (Classes.Any(c => c.Id == taught.Id) && YearEndRatings.GetValueOrDefault((taught.Id, enrolment)) is { } own)
        {
            return own;
        }

        List<string> before =
        [
            .. Earlier[enrolment].Where(e => e.Class.TeachesSameAs(taught) && StateOf(e.Class.Id, Terms[^1].Id).Locked)
                .Select(e => KeptBy(e.Class, e.Enrolment, Terms[^1]) is { } locked ? locked.YearEndRating : YearEndRatings.GetValueOrDefault((e.Class.Id, e.Enrolment)))
                .OfType<string>(),
        ];
        return before is [var only] ? only : null;
    }

    /// <summary>Whether the head decided that nothing the learner did in an area this section does not teach is counted.</summary>
    public bool IsLeftOut(IReadOnlyList<SheetClass> area, Guid enrolment) => area.All(c => IsLeftOut(c, enrolment));

    private bool IsLeftOut(SheetClass taught, Guid enrolment)
    {
        var terms = Terms.Where(t => EarlierIn(taught, enrolment, t).Count > 0).ToList();
        return !Classes.Any(c => c.Id == taught.Id) && terms.Count > 0
            && terms.TrueForAll(t => TermOf(taught, enrolment, t).Decision is { Choice: MovedTermChoice.NotCounted });
    }

    private bool HasRecords(EarlierRecord e, SheetTerm term) =>
        Outside.ContainsKey((e.Class.Id, term.Id, e.Enrolment)) || Ratings.ContainsKey((e.Class.Id, term.Id, e.Enrolment))
        || Items[(e.Class.Id, term.Id)].Any(i => IsAnswered(i, e.Enrolment)) || HasOwnGrade(KeptBy(e.Class, e.Enrolment, term));

    /// <summary>A grade that another class locked and that only came along is not one more grade.</summary>
    private static bool HasOwnGrade(KeptGrade? kept) => kept is { WasAway: false, Outcome: { HasMark: true } outcome } && (outcome.From is null || outcome.Decision is not null);

    private bool IsAnswered(SheetItem item, Guid enrolment) => Scores.ContainsKey((item.Id, enrolment)) || Excuses.ContainsKey((item.Id, enrolment));

    /// <summary>
    /// The one locked grade among the earlier classes, or null when there is none or more than one. Of several, the one
    /// the head had decided on already took the others into account.
    /// </summary>
    private TermOutcome? Brought(IReadOnlyList<EarlierRecord> before, SheetTerm term)
    {
        var locked = before.Where(e => StateOf(e.Class.Id, term.Id).Locked).Select(e => OfEarlier(e, term) with { From = EarlierClass.From(e) }).Where(o => o.HasMark).ToList();
        return locked is [var only] ? only : locked.Where(o => o.Decision is not null).ToList() is [var decided] ? decided : null;
    }

    private TermOutcome Undecided(IReadOnlyList<EarlierRecord> before, SheetTerm term) => None(
        term.Number, AnswerState.Held,
        [
            .. before.Select(e => StateOf(e.Class.Id, term.Id).Locked
                ? OfEarlier(e, term).HasMark
                    ? $"{e.Section}, which the learner left{On(e)}, locked a grade for this term, and so did another section."
                    : $"The learner has {Records} for this term in {e.Section}, which they left{On(e)}, and it was locked there without a grade for them."
                : $"The learner has {Records} for this term in {e.Section}, which they left{On(e)}, and it is not locked there."),
            $"The school head decides which {Records} count.",
        ]) with { NeedsDecision = true };

    private TermOutcome Decided(MovedTermDecision decision, SheetClass taught, Guid enrolment, IReadOnlyList<EarlierRecord> before, SheetTerm term)
    {
        switch (decision.Choice)
        {
            case MovedTermChoice.ThisSection:
                return Alone(taught, enrolment, term);
            case MovedTermChoice.EarlierSection when before.FirstOrDefault(e => e.Class.Id == decision.FromClass) is { } chosen:
                return OfEarlier(chosen, term) with { From = EarlierClass.From(chosen) };
            case MovedTermChoice.BothSections:
                var here = PartOf(taught, enrolment) with { BackOn = before.Where(e => e.Enrolment != enrolment).Max(e => e.GoneOn) };
                return WorkOut(taught, term, [here, .. before.Select(Part.Of)]);
            case MovedTermChoice.NotCounted:
                return None(term.Number, AnswerState.Refused, ["The school head decided that it does not count."]);
            default:
                return Undecided(before, term);
        }
    }

    private static string On(EarlierRecord e) => e.GoneOn is { } on ? $" on {on.InWords()}" : string.Empty;

    private TermOutcome WorkOut(SheetClass taught, SheetTerm term, IReadOnlyList<Part> parts)
    {
        if (!Policy.IsGiven)
        {
            return None(term.Number, Policy.State, Policy.Reasons);
        }

        if (Policy.Value.Descriptive is not null)
        {
            return RatedOf(term, parts);
        }

        if (parts.Any(p => Outside.ContainsKey((p.Class.Id, term.Id, p.Enrolment))))
        {
            return OutsideOf(term, parts);
        }

        if (taught.Group is not { } group)
        {
            return None(
                term.Number, AnswerState.Refused,
                [$"Which weights {taught.Area} uses is not known from its name. Choose the weights on the class."]);
        }

        var asked = parts.SelectMany(p => ItemsOf(p, term).Select(i => (Item: i, p.Enrolment))).ToList();
        if (RecordProblem([.. asked.Select(a => a.Item)]) is { } problem)
        {
            return None(term.Number, AnswerState.Refused, [problem]);
        }

        var result = TermGrading.FromScores(Policy.Value, group, ScoresOf(asked));
        return new TermOutcome(TermMark.From(term.Number, result), result.State, result.Reasons, GradeWork.From(result));
    }

    /// <summary>A rating is no number, so the mark stays empty and says why.</summary>
    private TermOutcome RatedOf(SheetTerm term, IReadOnlyList<Part> parts)
    {
        (Guid, Guid, Guid)? key = parts is [var rated] ? (rated.Class.Id, term.Id, rated.Enrolment) : null;
        var brought = key is { } one ? Outside.GetValueOrDefault(one) : null;
        var rating = key is { } own && Ratings.GetValueOrDefault(own) is { } given ? given
            : brought?.Code is { } code ? new SheetRating(code, $"Rated by {brought.School}.", brought.School)
            : null;
        return rating is not null
            ? new TermOutcome(new TermMark(term.Number, null, TermGrading.NotNumerical(Policy.Value)), AnswerState.Given, [], Rating: rating)
            : None(term.Number, AnswerState.Held, [brought is null ? "No rating is recorded for this term." : "What another school gave is a number, and this grade level has ratings. Cancel it and enter the rating."]);
    }

    private TermOutcome OutsideOf(SheetTerm term, IReadOnlyList<Part> parts)
    {
        if (parts is not [var one])
        {
            return None(term.Number, AnswerState.Refused, ["A grade from another school cannot be put together with scores. Decide which of them counts."]);
        }

        var brought = Outside[(one.Class.Id, term.Id, one.Enrolment)];
        if (brought.Grade is not { } grade)
        {
            return None(term.Number, AnswerState.Refused, ["What another school gave is a rating, and this grade level has grades. Cancel it and enter the grade."]);
        }

        var mark = TermMark.From(new OutsideGrade(brought.School, term.Number, grade, brought.Evidence));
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
