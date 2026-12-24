using System.Text.Json.Nodes;
using PhSchool.Rules.Grading;

namespace PhSchool.GradeRunner;

/// <summary>Operations that read the policy or the calendar and work nothing out from scores.</summary>
internal static class PolicyOperations
{
    private enum CalendarPart
    {
        OpeningBlock,
        InstructionalBlock,
        EndOfTermBlock,
        BreakDates,
        ClassDaysByMonth,
    }

    private enum MissingKind
    {
        Blank,
        Excused,
        Zero,
        EmptyComponent,
    }

    public static JsonObject GradingMode(CaseContext given)
    {
        GradingPolicy policy = given.Policy;
        NumericalGrading? numerical = policy.Numerical;
        return new JsonObject
        {
            ["system"] = Output.Word(policy.System.Value),
            ["zeroBased"] = numerical is null ? null : numerical.Transmutation.Value is null,
            ["transmuted"] = numerical is null ? null : numerical.Transmutation.Value is not null,
            ["ratings"] = policy.Descriptive is DescriptiveGrading ratings
                ? Output.Texts(ratings.Ratings.Value.Select(rating => rating.Code))
                : null,
            ["ratedBy"] = policy.Descriptive is DescriptiveGrading by ? Output.Word(by.RatedBy.Value) : null,
            ["passMark"] = numerical?.PassMark.Value,
            ["minimumGrade"] = numerical?.MinimumGrade.Value,
            ["minimumGradePlace"] = numerical is null ? null : Output.Word(numerical.FloorPlace.Value),
            ["terms"] = policy.Terms.Value,
            ["adoption"] = Output.Word(policy.Adoption.Kind),
            ["source"] = Output.Source(policy.System.Source),
        };
    }

    public static JsonObject Weights(CaseContext given)
    {
        LearningAreaGroup group = given.Group();
        if (TermGrading.WeightsFor(given.Policy, group, out _, out SubjectWeights row) is string problem)
        {
            throw new InputException(problem);
        }

        ComponentWeights weights = row.Weights.Value;
        static int? OrNone(int percent) => percent == 0 ? null : percent;
        return new JsonObject
        {
            ["group"] = Output.Word(group),
            ["writtenWorks"] = weights.WrittenWorks,
            ["performanceTasks"] = weights.PerformanceTasks,
            ["examinations"] = OrNone(weights.Examinations),
            ["examSplit"] = row.ExamSplit is Setting<ExamSplit> split
                ? new JsonObject
                {
                    ["firstSummative"] = OrNone(split.Value.FirstSummative),
                    ["secondSummative"] = OrNone(split.Value.SecondSummative),
                    ["termExam"] = split.Value.TermExam,
                }
                : null,
            ["source"] = Output.Source(row.Weights.Source),
            ["open"] = row.Weights.IsOpen || row.ExamSplit?.IsOpen == true,
            ["question"] = row.Weights.OpenQuestion ?? row.ExamSplit?.OpenQuestion,
        };
    }

    public static JsonObject Descriptor(CaseContext given)
    {
        if (given.Input.TextOrNull("code") is string code)
        {
            return Rating(given, code);
        }

        GivenGrade typed = given.FinalOrNull(given.Input, "grade") ?? throw given.Input.Missing("grade");
        int grade = typed.Grade;
        DescriptorBand band = given.Rules.DescriptorOf(grade);
        IEnumerable<string> others = typed.Doubts.OtherReadings.Select(other => given.Rules.DescriptorOf(other.Grade).English);
        return new JsonObject
        {
            ["grade"] = grade,
            ["english"] = band.English,
            ["filipino"] = band.Filipino,
            ["lowest"] = band.Lowest,
            ["highest"] = band.Highest,
            ["meaning"] = band.Meaning,
            ["couldDiffer"] = others.Any(other => other != band.English),
        };
    }

    private static JsonObject Rating(CaseContext given, string code)
    {
        bool numbers = given.Input.FlagOrNull("numericEquivalentRequired") ?? false;
        if (given.Policy.Descriptive is not DescriptiveGrading rules)
        {
            throw new InputException($"{given.Policy.GradeLevel} in school year {given.SchoolYear} is graded with numbers. Give 'grade'.");
        }

        if (rules.Find(code) is not DescriptiveRating rating)
        {
            throw new InputException($"'{code}' is not one of {string.Join(", ", rules.Ratings.Value.Select(r => r.Code))}.");
        }

        JsonObject? equivalent = null;
        if (numbers)
        {
            Answer<NumericEquivalent> answer = KeyStageOne.EquivalentOf(given.Policy, code);
            equivalent = answer.IsGiven
                ? new JsonObject
                {
                    ["lowest"] = answer.Value.Range.Lowest,
                    ["highest"] = answer.Value.Range.Highest,
                    ["mustSay"] = answer.Value.MustSay,
                }
                : throw new InputException(string.Join(" ", answer.Reasons));
        }

        return new JsonObject
        {
            ["code"] = rating.Code,
            ["english"] = rating.English,
            ["filipino"] = rating.Filipino,
            ["numericEquivalent"] = equivalent,
        };
    }

    public static JsonObject MissingScore(CaseContext given)
    {
        MissingKind kind = given.Input.ChoiceOrNull<MissingKind>("kind") ?? throw given.Input.Missing("kind");
        MissingScoreRules rules = given.Rules.MissingScores;
        Setting<ScoreTreatment> setting = kind switch
        {
            MissingKind.Blank => rules.Blank,
            MissingKind.Excused => rules.Excused,
            MissingKind.Zero => rules.Zero,
            _ => rules.EmptyComponent,
        };
        bool counts = setting.Value == ScoreTreatment.CountAsEntered;
        return new JsonObject
        {
            ["treatment"] = Output.Word(setting.Value),
            ["countsInRawTotal"] = counts,
            ["countsInHighestTotal"] = counts,
            ["termCanBeFinal"] = setting.Value != ScoreTreatment.HoldTheTerm,
            ["assumptions"] = Output.Assumptions([new AssumptionInForce(setting.Key, setting.OpenQuestion!)]),
        };
    }

    public static JsonObject CalendarFacts(CaseContext given)
    {
        Answer<SchoolCalendarFacts> answer = SchoolCalendars.For(given.SchoolYear);
        if (!answer.IsGiven)
        {
            throw new InputException(string.Join(" ", answer.Reasons));
        }

        SchoolCalendarFacts facts = answer.Value;
        if (given.Input.ChoiceOrNull<CalendarPart>("part") is CalendarPart part)
        {
            return EndOfTermBlocks(facts, part);
        }

        CalendarCheck check = SchoolCalendars.Check(
            facts, given.Input.WholeOrNull("classDays"), given.Input.DateOrNull("startsOn"), given.Input.WholeOrNull("terms"));
        return new JsonObject
        {
            ["termCount"] = facts.TermCount.Value,
            ["terms"] = facts.Terms.Value.Count == 0 ? null : Output.List(facts.Terms.Value, term => new JsonObject
            {
                ["term"] = term.Term,
                ["first"] = Day(term.First),
                ["last"] = Day(term.Last),
                ["classDays"] = term.ClassDays,
            }),
            ["totalClassDays"] = facts.TotalClassDays,
            ["mostClassDays"] = facts.MostClassDays.Value,
            ["fewestClassDays"] = facts.FewestClassDays.Value,
            ["earliestStart"] = Day(facts.Start.Value.Earliest),
            ["latestStart"] = Day(facts.Start.Value.Latest),
            ["problems"] = Output.Texts(check.Problems),
            ["warnings"] = Output.Texts(check.Warnings),
            ["assumptions"] = Output.List(
                new Setting[] { facts.TermCount, facts.Terms, facts.FewestClassDays }.Where(setting => setting.IsOpen),
                setting => new JsonObject { ["key"] = setting.Key, ["question"] = setting.OpenQuestion }),
        };
    }

    /// <summary>The sources date only the end of this block. Every other part of the calendar has no answer.</summary>
    private static JsonObject EndOfTermBlocks(SchoolCalendarFacts facts, CalendarPart part)
    {
        if (part != CalendarPart.EndOfTermBlock || facts.Terms.Value.Count == 0)
        {
            throw new InputException($"{Output.Camel(part.ToString())} of school year {facts.SchoolYear} is not known. No source on file gives it.");
        }

        EndOfTermRule rule = facts.EndOfTerm.Value;
        return new JsonObject
        {
            ["endOfTermBlocks"] = Output.List(facts.Terms.Value, term => new JsonObject
            {
                ["term"] = term.Term,
                ["first"] = null,
                ["last"] = Day(term.Last),
            }),
            ["fewestDays"] = rule.FewestDays,
            ["mostDays"] = rule.MostDays,
            ["progressReportsOnDay"] = rule.ProgressReportsOnDay,
            ["source"] = Output.Source(facts.EndOfTerm.Source),
        };
    }

    public static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
