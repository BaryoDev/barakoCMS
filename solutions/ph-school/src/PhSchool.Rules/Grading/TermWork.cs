namespace PhSchool.Rules.Grading;

internal sealed record PooledPart(ExactNumber? Percentage, decimal? RawTotal, decimal? HighestTotal);

/// <summary>The exact percentages a term grade is made of. A part that does not count is null.</summary>
internal sealed record TermParts(
    PooledPart WrittenWorks,
    PooledPart PerformanceTasks,
    PooledPart? FirstSummative,
    PooledPart? SecondSummative,
    PooledPart? TermExam,
    PooledPart? ExamTotal);

/// <summary>Weights the parts and rounds once, then does it again for each other way an open question could go.</summary>
internal sealed class TermWork(NumericalGrading rules, SubjectWeights weights, TermParts parts)
{
    public TermGradeResult Finish(
        IReadOnlyList<string> problems,
        IReadOnlyList<string> held,
        IReadOnlyList<string> warnings,
        IReadOnlyList<Setting?> scoreSettings)
    {
        Rounding rounding = new(rules.IntermediateRounding.Value, rules.HalfRounding.Value);
        IReadOnlyList<ComponentStep> steps = Steps(rounding);
        if (problems.Count > 0 || held.Count > 0)
        {
            return new TermGradeResult(
                problems.Count > 0 ? AnswerState.Refused : AnswerState.Held, problems.Count > 0 ? problems : held)
            {
                Group = weights.Group,
                Components = steps,
                Warnings = warnings,
            };
        }

        ExactNumber initial = InitialGrade(steps, rounding);
        IEnumerable<Rounding> others =
            from intermediate in new[] { IntermediateRounding.None, IntermediateRounding.TwoDecimals }
            from half in new[] { HalfRounding.Up, HalfRounding.Down, HalfRounding.ToEven }
            select new Rounding(intermediate, half);
        Setting?[] used = [weights.Weights, weights.ExamSplit, .. scoreSettings, rules.IntermediateRounding];
        return Grade(rules, initial, others.Select(other => (other, InitialGrade(Steps(other), other))), used) with
        {
            Group = weights.Group,
            Components = steps,
            Warnings = warnings,
        };
    }

    public static TermGradeResult FromInitialGrade(NumericalGrading rules, ExactNumber initial)
    {
        IntermediateRounding intermediate = rules.IntermediateRounding.Value;
        return Grade(
            rules,
            initial,
            [(new(intermediate, HalfRounding.Up), initial), (new(intermediate, HalfRounding.Down), initial)],
            []);
    }

    private static TermGradeResult Grade(
        NumericalGrading rules,
        ExactNumber initial,
        IEnumerable<(Rounding Rounding, ExactNumber Initial)> others,
        IReadOnlyList<Setting?> used)
    {
        int beforeFloor = Whole(rules, initial, rules.HalfRounding.Value);
        int grade = rules.Floored(FloorPlace.TermGrade, beforeFloor);
        List<OtherReading> readings = [];
        foreach ((Rounding rounding, ExactNumber otherInitial) in others)
        {
            int other = rules.Floored(FloorPlace.TermGrade, Whole(rules, otherInitial, rounding.Half));
            string key = rounding.Intermediate == rules.IntermediateRounding.Value
                ? rules.HalfRounding.Key
                : rules.IntermediateRounding.Key;
            if (other != grade && !readings.Exists(reading => reading.Grade == other && reading.Key == key))
            {
                readings.Add(new OtherReading(key, key == rules.HalfRounding.Key ? Doubts.InWords(rounding.Half) : rounding.InWords, other));
            }
        }

        bool underFloor = beforeFloor < rules.MinimumGrade.Value;
        if (underFloor)
        {
            readings.Add(grade == beforeFloor
                ? new OtherReading(rules.FloorPlace.Key, Doubts.FloorOnTerms, rules.MinimumGrade.Value)
                : new OtherReading(rules.MinimumGrade.Key, Doubts.NoFloor, beforeFloor));
        }

        return new TermGradeResult(AnswerState.Given, [])
        {
            InitialGrade = initial,
            GradeBeforeFloor = beforeFloor,
            TermGrade = grade,
            Transmuted = rules.Transmutation.Value is not null,
            Descriptor = rules.DescriptorOf(grade),
            OtherReadings = readings,
            Assumptions = AssumptionInForce.From(
            [
                .. used, rules.HalfRounding, underFloor ? rules.MinimumGrade : null, underFloor ? rules.FloorPlace : null,
            ]),
        };
    }

    private static int Whole(NumericalGrading rules, ExactNumber initial, HalfRounding half) =>
        rules.Transmutation.Value is TransmutationTable table ? table.GradeFor(initial, half) : initial.RoundToWhole(half);

    private static ExactNumber InitialGrade(IReadOnlyList<ComponentStep> steps, Rounding rounding) =>
        rounding.Step(ExactNumber.Sum(steps.Where(step => step.Weight > 0).Select(step => step.WeightedScore!.Value)));

    private IReadOnlyList<ComponentStep> Steps(Rounding rounding)
    {
        ComponentWeights shares = weights.Weights.Value;
        List<ComponentStep> steps =
        [
            Step(GradeComponent.WrittenWorks, parts.WrittenWorks, []),
            Step(GradeComponent.PerformanceTasks, parts.PerformanceTasks, []),
        ];
        if (weights.ExamSplit is Setting<ExamSplit> split)
        {
            IReadOnlyList<ExamPartStep> exams = ExamParts(split.Value, rounding);
            steps.Add(Step(GradeComponent.Examinations, new PooledPart(ExamPercentage(exams), null, null), exams));
        }

        return steps;

        ComponentStep Step(GradeComponent component, PooledPart part, IReadOnlyList<ExamPartStep> exams)
        {
            int weight = shares.Of(component);
            ExactNumber? percentage = part.Percentage is ExactNumber exact ? rounding.Step(exact) : null;
            ExactNumber? weighted = percentage is ExactNumber known ? rounding.Step(known * weight / 100) : null;
            return new ComponentStep(component, weight, part.RawTotal, part.HighestTotal, percentage, weighted, exams);
        }
    }

    private List<ExamPartStep> ExamParts(ExamSplit split, Rounding rounding)
    {
        List<ExamPartStep> steps = [];
        Add("Summative Test 1", split.FirstSummative, parts.FirstSummative);
        Add("Summative Test 2", split.SecondSummative, parts.SecondSummative);
        Add("Term Examination", split.TermExam, parts.TermExam);
        return steps;

        void Add(string name, int percent, PooledPart? part)
        {
            if (part is not null)
            {
                ExactNumber? percentage = part.Percentage is ExactNumber exact ? rounding.Step(exact) : null;
                steps.Add(new ExamPartStep(name, percent, part.RawTotal, part.HighestTotal, percentage));
            }
        }
    }

    /// <summary>Each examination counts by its own share, whatever its number of items.</summary>
    private ExactNumber? ExamPercentage(IReadOnlyList<ExamPartStep> exams)
    {
        if (parts.ExamTotal is PooledPart total)
        {
            return total.Percentage;
        }

        return exams.Any(exam => exam.Percentage is null)
            ? null
            : ExactNumber.Sum(exams.Select(exam => exam.Percentage!.Value * exam.Percent / 100));
    }
}

internal readonly record struct Rounding(IntermediateRounding Intermediate, HalfRounding Half)
{
    public string InWords =>
        (Intermediate == IntermediateRounding.None ? "nothing rounded before the term grade" : "two decimals at every step")
        + ", " + Doubts.InWords(Half);

    public ExactNumber Step(ExactNumber value) => Intermediate == IntermediateRounding.TwoDecimals ? value.Round(2, Half) : value;
}
