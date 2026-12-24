namespace PhSchool.Rules.Grading;

/// <summary>From raw scores to the term grade of one learning area.</summary>
public static class TermGrading
{
    public static TermGradeResult FromScores(GradingPolicy policy, LearningAreaGroup group, TermScores scores)
    {
        if (WeightsFor(policy, group, out NumericalGrading rules, out SubjectWeights weights) is string problem)
        {
            return TermGradeResult.Refused(problem);
        }

        MissingScoreRules missing = rules.MissingScores;
        List<ScorePool> pools = [];
        PooledPart Pool(string name, IReadOnlyList<RawScore> given)
        {
            ScorePool pool = ScorePool.Of(name, given, missing);
            pools.Add(pool);
            return new PooledPart(pool.Percentage, pool.RawTotal, pool.HighestTotal);
        }

        PooledPart Works(string name, int weight, IReadOnlyList<RawScore> given) =>
            weight == 0 && given.Count == 0 ? new PooledPart(null, null, null) : Pool(name, given);

        PooledPart? Exam(string name, int percent, RawScore? score) => percent == 0
            ? null
            : Pool(name, score is null ? [RawScore.Blank()] : [score]);

        if (UnexpectedExam(weights, scores.FirstSummative is not null, scores.SecondSummative is not null, scores.TermExam is not null)
            is string unexpected)
        {
            return TermGradeResult.Refused(unexpected);
        }

        ExamSplit split = weights.ExamSplit?.Value ?? new ExamSplit(0, 0, 0);
        TermParts parts = new(
            Works("Written/Oral Works", weights.Weights.Value.WrittenWorks, scores.WrittenWorks),
            Works("Product/Performance Tasks", weights.Weights.Value.PerformanceTasks, scores.PerformanceTasks),
            Exam("Summative Test 1", split.FirstSummative, scores.FirstSummative),
            Exam("Summative Test 2", split.SecondSummative, scores.SecondSummative),
            Exam("Term Examination", split.TermExam, scores.TermExam),
            ExamTotal: null);
        IEnumerable<string> warnings = pools.SelectMany(pool => pool.Warnings).Concat(CountWarnings(rules, weights, scores));
        return new TermWork(rules, weights, parts).Finish(
            [.. pools.SelectMany(pool => pool.Problems)],
            [.. pools.SelectMany(pool => pool.HeldBecause)],
            [.. warnings],
            [
                pools.Exists(pool => pool.HasExcused) ? missing.Excused : null,
                pools.Exists(pool => pool.HasZero) ? missing.Zero : null,
            ]);
    }

    public static TermGradeResult FromPercentages(GradingPolicy policy, LearningAreaGroup group, TermPercentages given)
    {
        if (WeightsFor(policy, group, out NumericalGrading rules, out SubjectWeights weights) is string problem)
        {
            return TermGradeResult.Refused(problem);
        }

        bool partsGiven = given.FirstSummative is not null || given.SecondSummative is not null || given.TermExam is not null;
        if (partsGiven && given.Examinations is not null)
        {
            return TermGradeResult.Refused("Give the examinations percentage or the separate examinations, not both.");
        }

        string? unexpected = weights.ExamSplit is null && given.Examinations is not null
            ? NoExaminations(weights)
            : UnexpectedExam(weights, given.FirstSummative is not null, given.SecondSummative is not null, given.TermExam is not null);
        if (unexpected is not null)
        {
            return TermGradeResult.Refused(unexpected);
        }

        PercentageReader reader = new();
        ExamSplit split = weights.ExamSplit?.Value ?? new ExamSplit(0, 0, 0);
        bool total = given.Examinations is not null;
        TermParts parts = new(
            reader.Read("Written/Oral Works", given.WrittenWorks, weights.Weights.Value.WrittenWorks > 0),
            reader.Read("Product/Performance Tasks", given.PerformanceTasks, weights.Weights.Value.PerformanceTasks > 0),
            split.FirstSummative == 0 || total ? null : reader.Read("Summative Test 1", given.FirstSummative),
            split.SecondSummative == 0 || total ? null : reader.Read("Summative Test 2", given.SecondSummative),
            split.TermExam == 0 || total ? null : reader.Read("Term Examination", given.TermExam),
            total ? reader.Read("Examinations", given.Examinations) : null);
        return new TermWork(rules, weights, parts).Finish(reader.Problems, reader.Held, [], []);
    }

    /// <summary>Only the last step, for an initial grade that was worked out somewhere else.</summary>
    public static TermGradeResult FromInitialGrade(GradingPolicy policy, decimal initialGrade)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return TermGradeResult.Refused(NotNumerical(policy));
        }

        return initialGrade is < 0 or > 100
            ? TermGradeResult.Refused("An initial grade is 0 to 100.")
            : TermWork.FromInitialGrade(rules, ExactNumber.From(initialGrade));
    }

    public static string NotNumerical(GradingPolicy policy) =>
        $"{policy.GradeLevel} in school year {policy.SchoolYear} is graded with descriptors, not numbers.";

    /// <summary>Null when the group has weights, or the reason it has none.</summary>
    public static string? WeightsFor(
        GradingPolicy policy, LearningAreaGroup group, out NumericalGrading rules, out SubjectWeights weights)
    {
        rules = policy.Numerical!;
        weights = null!;
        if (policy.Numerical is null)
        {
            return NotNumerical(policy);
        }

        if (rules.Weights.TryGetValue(group, out SubjectWeights? found))
        {
            weights = found;
            return null;
        }

        return rules.NoWeightsBecause
            ?? $"No weights are on file for {LearningAreas.NameOf(group)} in {policy.GradeLevel}.";
    }

    private static string NoExaminations(SubjectWeights weights) =>
        $"{LearningAreas.NameOf(weights.Group)} have no examinations, so no examination score can be given.";

    private static string? UnexpectedExam(SubjectWeights weights, bool first, bool second, bool term)
    {
        if (weights.ExamSplit is not Setting<ExamSplit> split)
        {
            return first || second || term ? NoExaminations(weights) : null;
        }

        return (first && split.Value.FirstSummative == 0) || (second && split.Value.SecondSummative == 0)
            ? $"In {LearningAreas.NameOf(weights.Group)} only the Term Examination counts, so no summative test score can be given."
            : null;
    }

    private static IEnumerable<string> CountWarnings(NumericalGrading rules, SubjectWeights weights, TermScores scores)
    {
        if (rules.ExpectedScores?.Value is not ExpectedScores expected || weights.ExamSplit is null)
        {
            yield break;
        }

        if (scores.WrittenWorks.Count < expected.FewestWritten || scores.WrittenWorks.Count > expected.MostWritten)
        {
            yield return $"A term usually has {expected.FewestWritten} to {expected.MostWritten} written or oral works.";
        }

        if (scores.PerformanceTasks.Count < expected.FewestPerformance || scores.PerformanceTasks.Count > expected.MostPerformance)
        {
            yield return $"A term usually has {expected.FewestPerformance} to {expected.MostPerformance} products or performance tasks.";
        }
    }

    private sealed class PercentageReader
    {
        public List<string> Problems { get; } = [];

        public List<string> Held { get; } = [];

        public PooledPart Read(string name, decimal? percentage, bool counts = true)
        {
            if (percentage is null)
            {
                if (counts)
                {
                    Held.Add($"{name} has no percentage yet.");
                }

                return new PooledPart(null, null, null);
            }

            if (percentage is < 0 or > 100)
            {
                Problems.Add($"{name}: a percentage is 0 to 100.");
                return new PooledPart(null, null, null);
            }

            return new PooledPart(ExactNumber.From(percentage.Value), null, null);
        }
    }
}
