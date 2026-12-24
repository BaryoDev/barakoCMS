using System.Globalization;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>
/// The only place that asks the grading rules. It passes scores in and turns answers into words. No weight,
/// rounding or passing mark is written here.
/// </summary>
internal static class Grades
{
    public static ClassRecordView ClassRecord(DemoState state, string recordId)
    {
        ClassRecord record = state.Records.First(r => r.Id == recordId);
        GradingPolicy policy = Policy(state);
        SubjectWeights? weights = GroupOf(state, record.Subject) is LearningAreaGroup group
            ? policy.Numerical?.Weights.GetValueOrDefault(group)
            : null;
        Learner[] learners = [.. ClassSheets.ClassList(state).Select(x => x.Learner)];
        return new ClassRecordView(
            AreaOf(policy, record.Subject)?.Name,
            [.. record.Items.GroupBy(i => ComponentOf(i.Kind)).Select(g => new ScoreGroup(NameOf(g.Key), weights is null ? null : $"{weights.Weights.Value.Of(g.Key)}%", g.Count()))],
            [.. learners.Select(l => View(l, policy, TermGrade(state, policy, record, l.Id)))],
            HasBlanks(record, learners.Select(l => l.Id)),
            weights is null ? null : Say.Source(weights.Weights.Source));
    }

    public static ReportCardView ReportCard(DemoState state, string learnerId, int throughTerm)
    {
        GradingPolicy policy = Policy(state);
        YearOfGrades year = Year(state, policy, learnerId, throughTerm);
        Answer<ReportCard> card = Card(state, policy, learnerId, throughTerm, year);
        bool hasBlanks = state.Records.Any(r => r.Term <= throughTerm && HasBlanks(r, [learnerId]));
        if (!card.IsGiven)
        {
            return new ReportCardView(card.Reasons, [], "", [], [], [], hasBlanks);
        }

        return new ReportCardView(
            [],
            SheetViews.All(ReportCardForm.Draw(card.Value)),
            $"report-card-{card.Value.Learner.LastName}-term-{throughTerm}.xlsx".Replace(' ', '-'),
            throughTerm == policy.Terms.Value ? Results(card.Value) : [],
            [.. card.Value.StaffNotes.Select(InPlainWords)],
            Open(year, card.Value),
            hasBlanks);
    }

    /// <summary>What the report card of the whole year works out, for the forms that ask for it.</summary>
    public static YearEnd EndOfYear(DemoState state, string learnerId)
    {
        GradingPolicy policy = Policy(state);
        return EndOfYear(state, policy, learnerId, Year(state, policy, learnerId, policy.Terms.Value));
    }

    /// <param name="state">The school.</param>
    /// <param name="nobodyHasARecord">False when the school has not said whether anyone has a derogatory record.</param>
    public static AwardsView Awards(DemoState state, bool nobodyHasARecord)
    {
        GradingPolicy policy = Policy(state);
        List<AwardCandidate> candidates = [];
        List<NotDecided> waiting = [];
        foreach (Learner learner in ClassSheets.ClassList(state).Select(x => x.Learner))
        {
            YearOfGrades year = Year(state, policy, learner.Id, policy.Terms.Value);
            string name = PersonNames.Display(learner);
            if (EndOfYear(state, policy, learner.Id, year).Average is GeneralAverageResult average)
            {
                candidates.Add(AwardCandidate.From(name, average, [.. year.Areas.Select(area => area.Final!.Value)], nobodyHasARecord ? false : null));
            }
            else
            {
                waiting.Add(new NotDecided(name, "There is no general average yet."));
            }
        }

        AwardList list = PhSchool.Rules.Grading.Awards.AcademicExcellenceList(policy, candidates);
        return new AwardsView(
            list.Awardees,
            [.. waiting.Concat(list.NotDecided).OrderBy(one => one.Name, FilipinoNameOrder.Instance).Select(one => new WaitingLearner(one.Name, one.Reason))],
            list.CouldDiffer,
            policy.Awards.AcademicExcellence.OpenQuestion);
    }

    public static string ReportCardWorkbook(DemoState state, string learnerId, int throughTerm)
    {
        GradingPolicy policy = Policy(state);
        ReportCard card = Card(state, policy, learnerId, throughTerm, Year(state, policy, learnerId, throughTerm)).Value;
        return Convert.ToBase64String(XlsxWriter.Write(ReportCardForm.Draw(card).Workbook));
    }

    private static YearEnd EndOfYear(DemoState state, GradingPolicy policy, string learnerId, YearOfGrades year)
    {
        Answer<ReportCard> card = Card(state, policy, learnerId, policy.Terms.Value, year);
        return card.IsGiven ? new YearEnd(card.Value.AverageResult, card.Value.PromotionResult) : new YearEnd(null, null);
    }

    private static GradingPolicy Policy(DemoState state) =>
        GradingPolicyTable.For(state.Section.SchoolYear, state.Section.GradeLevel).Value;

    private static LearningAreaGroup? GroupOf(DemoState state, string subject) =>
        LearningAreas.GroupOf(subject, state.Section.GradeLevel);

    private static CompositeArea? AreaOf(GradingPolicy policy, string subject) =>
        policy.Numerical?.CompositeAreas.Value.FirstOrDefault(area => area.Parts.Contains(subject));

    private static TermGradeResult TermGrade(DemoState state, GradingPolicy policy, ClassRecord record, string learnerId)
    {
        if (GroupOf(state, record.Subject) is not LearningAreaGroup group)
        {
            return new TermGradeResult(AnswerState.Refused, [$"No row of weights is known for {record.Subject}."]);
        }

        decimal?[]? scores = record.Scores.GetValueOrDefault(learnerId);
        List<RawScore> Of(ScoreKind kind) =>
        [
            .. record.Items.Index().Where(x => x.Item.Kind == kind)
                .Select(x => scores?[x.Index] is decimal score ? RawScore.Recorded(score, x.Item.Highest) : RawScore.Blank(x.Item.Highest)),
        ];
        TermGradeResult result = TermGrading.FromScores(policy, group, new TermScores(
            Of(ScoreKind.Written),
            Of(ScoreKind.Performance),
            Of(ScoreKind.FirstSummative).FirstOrDefault(),
            Of(ScoreKind.SecondSummative).FirstOrDefault(),
            Of(ScoreKind.TermExam).FirstOrDefault()));
        return result with { Reasons = [.. result.Reasons.Select(reason => WithItemNames(record, reason))] };
    }

    /// <summary>The rules count the scores of a part. The teacher knows them by the name of the column.</summary>
    private static string WithItemNames(ClassRecord record, string reason)
    {
        foreach ((ScoreKind kind, string part) in ((ScoreKind, string)[])[(ScoreKind.Written, "Written/Oral Works"), (ScoreKind.Performance, "Product/Performance Tasks")])
        {
            foreach ((int index, ScoreItem item) in record.Items.Where(i => i.Kind == kind).Index())
            {
                reason = reason.Replace($"{part}, score {index + 1} ", $"{item.Name} ", StringComparison.Ordinal);
            }
        }

        return reason;
    }

    private static TermGradeView View(Learner learner, GradingPolicy policy, TermGradeResult result) => new(
        learner.Id,
        PersonNames.Display(learner),
        result.State switch
        {
            AnswerState.Given => GradeState.Given,
            AnswerState.Held => GradeState.Held,
            _ => GradeState.Refused,
        },
        Whole(result.TermGrade),
        [.. result.OtherReadings.Select(other => Whole(other.Grade)!).Distinct()],
        result.Descriptor?.English,
        result.Reasons,
        [.. result.Components.SelectMany(Steps)],
        result.InitialGrade is ExactNumber initial ? Near(initial) : null,
        result.FloorUsed
            ? $"The scores give {Whole(result.GradeBeforeFloor)}. The lowest grade a card shows is {policy.Numerical!.MinimumGrade.Value}, so that is used."
            : null,
        Merge(result.Assumptions, result.OtherReadings.Select(other => (other, ""))),
        result.Warnings);

    private static IEnumerable<GradeStep> Steps(ComponentStep step) =>
    [
        new(
            NameOf(step.Component),
            false,
            Raw(step.RawTotal, step.HighestTotal),
            step.Percentage is ExactNumber percentage ? Near(percentage) : null,
            $"{step.Weight}% of the grade",
            step.WeightedScore is ExactNumber weighted ? Near(weighted) : null),
        .. step.ExamParts.Select(part => new GradeStep(
            part.Name,
            true,
            Raw(part.RawTotal, part.HighestTotal),
            part.Percentage is ExactNumber known ? Near(known) : null,
            $"{part.Percent}% of the examinations",
            null)),
    ];

    /// <summary>Every open rule once, with the other grades it could give. Nothing is left out quietly.</summary>
    private static IReadOnlyList<OpenRule> Merge(
        IEnumerable<AssumptionInForce> assumptions, IEnumerable<(OtherReading Reading, string Where)> others)
    {
        ILookup<string, string> byKey = others.ToLookup(
            other => other.Reading.Key,
            other => $"{other.Where}{Whole(other.Reading.Grade)}, with this answer instead: {other.Reading.Choice}.");
        return
        [
            .. assumptions.DistinctBy(a => a.Key).Select(a => new OpenRule(a.Question, [.. byKey[a.Key].Distinct()]))
                .OrderByDescending(rule => rule.Others.Count > 0),
        ];
    }

    private static YearOfGrades Year(DemoState state, GradingPolicy policy, string learnerId, int throughTerm)
    {
        List<SubjectYear> subjects = [];
        foreach (IGrouping<string, ClassRecord> subject in state.Records.Where(r => r.Term <= throughTerm).GroupBy(r => r.Subject))
        {
            List<(int Term, TermGradeResult Result)> terms = [.. subject.OrderBy(r => r.Term).Select(r => (r.Term, TermGrade(state, policy, r, learnerId)))];
            List<TermMark> marks = [.. terms.Select(t => TermMark.From(t.Term, t.Result with { Reasons = Short(t.Result.Reasons) }))];
            subjects.Add(new SubjectYear(subject.Key, marks, [.. terms.Select(t => t.Result)], Final(policy, throughTerm, marks)));
        }

        List<AreaYear> areas = [];
        foreach (SubjectYear subject in subjects)
        {
            CompositeArea? whole = AreaOf(policy, subject.Name);
            if (whole is null)
            {
                areas.Add(new AreaYear(subject.Name, subject.Marks, subject.Final, []));
            }
            else if (!areas.Exists(area => area.Name == whole.Name))
            {
                areas.Add(Composite(policy, whole, [.. subjects.Where(s => whole.Parts.Contains(s.Name))], throughTerm));
            }
        }

        return new YearOfGrades(subjects, areas);
    }

    /// <summary>The card has room for one line about each grade. The class record names every missing score.</summary>
    private static IReadOnlyList<string> Short(IReadOnlyList<string> reasons) =>
        reasons.Count > 2 ? [reasons[0], $"And {reasons.Count - 1} more."] : reasons;

    private static AreaYear Composite(GradingPolicy policy, CompositeArea whole, IReadOnlyList<SubjectYear> parts, int throughTerm)
    {
        Answer<CompositeResult> result = CompositeGrading.Compute(policy, whole.Name, [.. parts.Select(p => new CompositePart(p.Name, p.Marks))]);
        return result.IsGiven
            ? new AreaYear(whole.Name, [.. result.Value.Terms.Where(mark => mark.Term <= throughTerm)], result.Value.Final, parts)
            : new AreaYear(whole.Name, [], result.NoAnswer<FinalGradeResult>(), parts);
    }

    private static Answer<FinalGradeResult>? Final(GradingPolicy policy, int throughTerm, IReadOnlyList<TermMark> marks) =>
        throughTerm < policy.Terms.Value ? null : FinalGrading.Compute(policy, marks);

    private static Answer<ReportCard> Card(DemoState state, GradingPolicy policy, string learnerId, int throughTerm, YearOfGrades year) =>
        ReportCards.Numerical(policy, new NumericalCardInput(
            state.School,
            state.Learners.First(l => l.Id == learnerId),
            state.Section,
            throughTerm,
            [
                .. year.Areas.SelectMany(area => area.Parts
                    .Select(part => new GradeLine(part.Name, part.Marks, IsPart: true))
                    .Prepend(new GradeLine(area.Name, area.Parts.Count > 0 ? [] : area.Marks))),
            ],
            [.. Enumerable.Range(1, throughTerm).Select(term => Attendance(state, learnerId, term))]));

    private static TermAttendance Attendance(DemoState state, string learnerId, int term)
    {
        DateOnly first = term == 1 ? DateOnly.MinValue : state.Policy.TermEnds[term - 2].AddDays(1);
        return AttendanceMonths.Between(state, learnerId, first, state.Policy.TermEnds[term - 1]) is var (days, absent, late)
            ? new TermAttendance(term, days, days - absent, absent, late)
            : new TermAttendance(term, null, null, null, null);
    }

    /// <summary>The card leaves a result blank with the reason in its notes, so the page says the same reason.</summary>
    private static IReadOnlyList<string> Results(ReportCard card) =>
    [
        .. card.AverageResult is GeneralAverageResult average
            ? [$"General average: {Whole(average.Average)}, {average.Descriptor.English}. The exact average is {Near(average.Mean)}."]
            : card.Notes.Where(note => note.StartsWith("General average", StringComparison.Ordinal)),
        .. card.PromotionResult is PromotionResult promotion ? [$"{Words(promotion)} {promotion.Reason}"] : Array.Empty<string>(),
    ];

    public static string Words(PromotionResult promotion) => promotion switch
    {
        { IsFinal: false } => "For the school head to decide.",
        { Outcome: PromotionOutcome.SummerRemedialClass } => $"{Words(promotion.Outcome)}: {string.Join(", ", promotion.FailedAreas)}.",
        _ => $"{Words(promotion.Outcome)}.",
    };

    private static string Words(PromotionOutcome outcome) => outcome switch
    {
        PromotionOutcome.Promoted => "Promoted",
        PromotionOutcome.SummerRemedialClass => "For the Summer Remedial Class",
        PromotionOutcome.ConditionallyPromoted => "Conditionally promoted",
        _ => "Retained",
    };

    /// <summary>A note names a rule and an outcome the way the code does. A school office reads words.</summary>
    private static string InPlainWords(string note)
    {
        foreach (PromotionOutcome outcome in Enum.GetValues<PromotionOutcome>())
        {
            note = note.Replace($"The promotion would be {outcome} ", $"The remark would be \"{Words(outcome)}\" ", StringComparison.Ordinal);
        }

        int key = note.LastIndexOf(" (", StringComparison.Ordinal);
        return key > 0 && note.EndsWith(").", StringComparison.Ordinal) && !note[(key + 2)..^2].Contains(' ') ? note[..key] + "." : note;
    }

    private static IReadOnlyList<OpenRule> Open(YearOfGrades year, ReportCard card)
    {
        IEnumerable<(TermGradeResult Result, string Where)> terms = year.Subjects.SelectMany(subject =>
            subject.Results.Select((result, i) => (result, $"{subject.Name}, Term {i + 1}: ")));
        List<(FinalGradeResult Final, string Where)> finals =
        [
            .. year.Areas.SelectMany(area => area.Parts.Select(part => (part.Name, part.Final)).Prepend((area.Name, area.Final)))
                .Where(x => x.Final is { IsGiven: true }).Select(x => (x.Final!.Value, $"{x.Name}, final grade: ")),
        ];
        GeneralAverageResult? average = card.AverageResult;
        return Merge(
            [
                new AssumptionInForce(ReportCards.Layout.Key, ReportCards.Layout.OpenQuestion!),
                .. terms.SelectMany(t => t.Result.Assumptions),
                .. finals.SelectMany(f => f.Final.Assumptions),
                .. average?.Assumptions ?? [],
                .. card.PromotionResult?.Assumptions ?? [],
            ],
            [
                .. terms.SelectMany(t => t.Result.OtherReadings.Select(other => (other, t.Where))),
                .. finals.SelectMany(f => f.Final.OtherReadings.Select(other => (other, f.Where))),
                .. (average?.OtherReadings ?? []).Select(other => (other, "General average: ")),
            ]);
    }

    private static bool HasBlanks(ClassRecord record, IEnumerable<string> learners) =>
        learners.Any(id => record.Scores.GetValueOrDefault(id) is not decimal?[] scores || scores.Contains(null));

    private static GradeComponent ComponentOf(ScoreKind kind) => kind switch
    {
        ScoreKind.Written => GradeComponent.WrittenWorks,
        ScoreKind.Performance => GradeComponent.PerformanceTasks,
        _ => GradeComponent.Examinations,
    };

    private static string NameOf(GradeComponent component) => component switch
    {
        GradeComponent.WrittenWorks => "Written and oral works",
        GradeComponent.PerformanceTasks => "Products and performance tasks",
        _ => "Examinations",
    };

    private static string? Raw(decimal? score, decimal? highest) =>
        score is null || highest is null or 0 ? null : string.Create(CultureInfo.InvariantCulture, $"{score:0.##} of {highest:0.##}");

    private static string? Whole(int? grade) => grade?.ToString(CultureInfo.InvariantCulture);

    /// <summary>Two decimals, or more when two would look like an exact half that it is not.</summary>
    private static string Near(ExactNumber number)
    {
        int places = 2;
        while (places < 8 && LooksHalf(number.ToDecimal(places)) && ExactNumber.From(number.ToDecimal(places)) != number)
        {
            places++;
        }

        return number.ToDecimal(places).ToString("0.########", CultureInfo.InvariantCulture);

        static bool LooksHalf(decimal value) => value - Math.Floor(value) is 0.5m;
    }

    private sealed record SubjectYear(string Name, IReadOnlyList<TermMark> Marks, IReadOnlyList<TermGradeResult> Results, Answer<FinalGradeResult>? Final);

    private sealed record AreaYear(string Name, IReadOnlyList<TermMark> Marks, Answer<FinalGradeResult>? Final, IReadOnlyList<SubjectYear> Parts);

    private sealed record YearOfGrades(IReadOnlyList<SubjectYear> Subjects, IReadOnlyList<AreaYear> Areas);
}

/// <summary>Null while the card leaves it blank.</summary>
internal sealed record YearEnd(GeneralAverageResult? Average, PromotionResult? Promotion);
