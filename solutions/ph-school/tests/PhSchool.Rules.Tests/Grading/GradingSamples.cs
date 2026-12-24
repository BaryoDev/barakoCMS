using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Rules.Tests.Grading;

internal static class GradingSamples
{
    public static GradingPolicy Policy(int grade = 7, int year = 2027, SchoolChoices? choices = null) =>
        GradingPolicyTable.For(new SchoolYear(year), new GradeLevel(grade), choices: choices).Value;

    /// <summary>A term grade whose three components have these percentages.</summary>
    public static TermGradeResult Term(
        decimal written, decimal performance, decimal exams, SchoolChoices? choices = null, LearningAreaGroup group = LearningAreaGroup.Academic) =>
        TermGrading.FromPercentages(Policy(choices: choices), group, new TermPercentages(written, performance, exams));

    public static TermGradeResult FromInitial(decimal initialGrade, int year = 2027, SchoolChoices? choices = null) =>
        TermGrading.FromInitialGrade(Policy(year: year, choices: choices), initialGrade);

    public static IReadOnlyList<TermMark> Marks(params int?[] grades) => [.. grades.Select((grade, i) => new TermMark(i + 1, grade))];

    public static RawScore Of(decimal score, decimal highest) => RawScore.Recorded(score, highest);

    /// <summary>Good scores everywhere, for a test that changes one of them.</summary>
    public static TermScores Scores() => new(
        [Of(8, 10), Of(8, 10), Of(8, 10)], [Of(40, 50), Of(40, 50)], Of(16, 20), Of(16, 20), Of(40, 50));
}
