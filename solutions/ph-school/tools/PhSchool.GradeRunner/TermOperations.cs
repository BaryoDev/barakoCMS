using System.Text.Json.Nodes;
using PhSchool.Rules.Grading;

namespace PhSchool.GradeRunner;

/// <summary>Operations of one learning area in one term.</summary>
internal static class TermOperations
{
    public static JsonObject ComponentPercentage(CaseContext given)
    {
        GradeComponent component = given.Input.ChoiceOrNull<GradeComponent>("component") ?? throw given.Input.Missing("component");
        return component == GradeComponent.Examinations ? Examinations(given) : Pooled(given, component);
    }

    public static JsonObject InitialGrade(CaseContext given)
    {
        TermGradeResult result = FromScoresOrPercentages(given);
        JsonObject output = Start(result);
        AddInitial(output, result);
        output["components"] = Output.List(result.Components, Output.Component);
        output["assumptions"] = Output.Assumptions(result.Assumptions);
        output["warnings"] = Output.Texts(result.Warnings);
        return output;
    }

    public static JsonObject Transmute(CaseContext given)
    {
        TermGradeResult result = TermGrading.FromInitialGrade(given.Policy, given.Input.Number("initialGrade"));
        JsonObject output = Start(result);
        output["transmutationApplies"] = result.Transmuted;
        output["transmutedGrade"] = result.Transmuted ? result.GradeBeforeFloor : null;
        output["termGrade"] = result.TermGrade;
        output["gradeBeforeFloor"] = result.GradeBeforeFloor;
        output["floorUsed"] = result.FloorUsed;
        Output.AddDoubts(output, result.Doubts);
        return output;
    }

    public static JsonObject TermGrade(CaseContext given)
    {
        TermGradeResult result = given.Input.NumberOrNull("initialGrade") is decimal initial
            ? TermGrading.FromInitialGrade(given.Policy, initial)
            : FromScoresOrPercentages(given);
        JsonObject output = Start(result);
        output["termGrade"] = result.TermGrade;
        output["gradeBeforeFloor"] = result.GradeBeforeFloor;
        output["floorUsed"] = result.FloorUsed;
        AddInitial(output, result);
        output["transmuted"] = result.Transmuted;
        output["descriptor"] = result.Descriptor?.English;
        output["descriptorFilipino"] = result.Descriptor?.Filipino;
        output["components"] = Output.List(result.Components, Output.Component);
        Output.AddDoubts(output, result.Doubts);
        output["warnings"] = Output.Texts(result.Warnings);
        return output;
    }

    private static JsonObject Pooled(CaseContext given, GradeComponent component)
    {
        ScorePool pool = ScorePool.Of(Output.Word(component), Scores(given.Input, "scores"), given.Rules.MissingScores);
        if (pool.Problems.Count > 0)
        {
            throw new InputException(string.Join(" ", pool.Problems));
        }

        ExactNumber? percentage = pool.PercentageFor(given.Rules);
        return new JsonObject
        {
            ["state"] = percentage is null ? "held" : "given",
            ["reasons"] = Output.Texts(pool.HeldBecause),
            ["rawTotal"] = pool.RawTotal,
            ["highestTotal"] = pool.HighestTotal,
            ["percentage"] = Output.Shown(percentage),
            ["percentageExact"] = percentage?.ToString(),
            ["assumptions"] = Output.Assumptions(pool.AssumptionsFor(given.Rules)),
            ["warnings"] = Output.Texts(pool.Warnings),
        };
    }

    /// <summary>
    /// The rules work out a whole term, so the other two components get a full score. Any reason to hold or
    /// refuse is then about the examinations.
    /// </summary>
    private static JsonObject Examinations(CaseContext given)
    {
        RawScore full = RawScore.Recorded(1, 1);
        LearningAreaGroup group = given.Group();
        TermGradeResult result = TermGrading.FromScores(given.Policy, group, new TermScores([full], [full], Exam(given, "firstSummative"), Exam(given, "secondSummative"), Exam(given, "termExam")));
        JsonObject output = Start(result);
        ComponentStep step = result.Components.FirstOrDefault(step => step.Component == GradeComponent.Examinations)
            ?? throw new InputException($"{LearningAreas.NameOf(group)} have no examinations.");
        output["percentage"] = Output.Shown(step.Percentage);
        output["percentageExact"] = step.Percentage?.ToString();
        output["examinations"] = Output.Component(step)["examinations"]!.DeepClone();
        output["assumptions"] = Output.Assumptions(result.Assumptions);
        return output;
    }

    private static TermGradeResult FromScoresOrPercentages(CaseContext given)
    {
        CaseInput input = given.Input;
        if (input.ObjectOrNull("percentages") is not CaseInput percentages)
        {
            LearningAreaGroup group = given.Group();
            _ = given.Rules;
            return TermGrading.FromScores(given.Policy, group, new TermScores(
                Scores(input, "writtenWorks"),
                Scores(input, "performanceTasks"),
                Exam(given, "firstSummative"),
                Exam(given, "secondSummative"),
                Exam(given, "termExam")));
        }

        TermPercentages read = new(
            percentages.NumberOrNull("writtenWorks"),
            percentages.NumberOrNull("performanceTasks"),
            percentages.NumberOrNull("examinations"),
            percentages.NumberOrNull("firstSummative"),
            percentages.NumberOrNull("secondSummative"),
            percentages.NumberOrNull("termExam"));
        percentages.RefuseTheRest();
        return TermGrading.FromPercentages(given.Policy, given.Group(), read);
    }

    private static JsonObject Start(TermGradeResult result) => result.State == AnswerState.Refused
        ? throw new InputException(string.Join(" ", result.Reasons))
        : new JsonObject { ["state"] = Output.Word(result.State), ["reasons"] = Output.Texts(result.Reasons) };

    private static void AddInitial(JsonObject output, TermGradeResult result)
    {
        output["initialGrade"] = Output.Shown(result.InitialGrade);
        output["initialGradeExact"] = result.InitialGrade?.ToString();
    }

    /// <summary>A list that is left out or null is empty, so the term is held and not refused.</summary>
    private static IReadOnlyList<RawScore> Scores(CaseInput input, string name) =>
        input.Has(name) ? [.. input.Objects(name).Select(Score)] : [];

    private static RawScore? Exam(CaseContext given, string name) =>
        given.Input.ObjectOrNull(name) is CaseInput score ? Score(score) : null;

    private static RawScore Score(CaseInput input)
    {
        decimal? score = input.NumberOrNull("score");
        decimal? highest = input.NumberOrNull("highest");
        ScoreStatus status = input.ChoiceOrNull<ScoreStatus>("status") ?? (score is null ? ScoreStatus.Blank : ScoreStatus.Recorded);
        string? reason = input.TextOrNull("reason");
        string? approvedBy = input.TextOrNull("approvedBy");
        input.RefuseTheRest();
        if (status != ScoreStatus.Recorded && score is not null)
        {
            throw new InputException($"A score that is {Output.Word(status)} cannot also have a number.");
        }

        return status switch
        {
            ScoreStatus.Blank => RawScore.Blank(highest),
            ScoreStatus.Excused => RawScore.Excused(highest, reason, approvedBy),
            _ => RawScore.Recorded(score ?? throw input.Missing("score"), highest ?? throw input.Missing("highest")),
        };
    }
}
