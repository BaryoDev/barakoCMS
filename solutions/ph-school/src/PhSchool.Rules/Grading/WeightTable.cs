using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

internal static class WeightTable
{
    private const string RowNotSeen = "This row is missing from the clearest copy of Table 10.";

    public static Setting<ExamSplit> UsualSplit { get; } = new("ex.split", new ExamSplit(30, 30, 40), GradingSources.ExamSplit);

    private static Setting<ExamSplit> TermExamOnly { get; } = new(
        "ex.termExamOnly",
        new ExamSplit(0, 0, 100),
        GradingSources.TermExamOnly,
        "That only the term examination counts in these subjects is still to be confirmed in Table 10.");

    public static IReadOnlyDictionary<LearningAreaGroup, SubjectWeights> For(GradeLevel gradeLevel) =>
        (gradeLevel.Value switch
        {
            <= 3 => KeyStageOne,
            <= 10 => Grades4To10,
            _ => SeniorHigh,
        }).ToDictionary(row => row.Group);

    private static SubjectWeights Academic { get; } = Row(
        LearningAreaGroup.Academic, new("weights.G3-G10.academic", new(20, 50, 30), GradingSources.Table9));

    private static IReadOnlyList<SubjectWeights> KeyStageOne { get; } =
    [
        Academic,
        Row(LearningAreaGroup.Makabansa, new(
            "weights.G3.makabansa",
            new(20, 50, 30),
            GradingSources.KeyStageOneWeights,
            "The weights were printed for school year 2026-2027 and carried over.")),
        Row(LearningAreaGroup.EppTle, KeyStageOneSpecial),
        Row(LearningAreaGroup.Mapeh, KeyStageOneSpecial),
    ];

    private static Setting<ComponentWeights> KeyStageOneSpecial => new(
        "weights.G3.EPP_TLE_MAPEH",
        new(20, 60, 20),
        GradingSources.Table9,
        "Whether a grade below Grade 4 has this learning area was not found. If it has, it follows Table 9.");

    private static IReadOnlyList<SubjectWeights> Grades4To10 { get; } =
    [
        Academic,
        Row(LearningAreaGroup.EppTle, new("weights.G4-G10.EPP_TLE_MAPEH", new(20, 60, 20), GradingSources.Table9)),
        Row(LearningAreaGroup.Mapeh, new("weights.G4-G10.EPP_TLE_MAPEH", new(20, 60, 20), GradingSources.Table9)),
    ];

    private static IReadOnlyList<SubjectWeights> SeniorHigh { get; } =
    [
        Row(LearningAreaGroup.ShsCore, new("weights.SHS.core", new(20, 50, 30), GradingSources.Table10)),
        Row(LearningAreaGroup.ShsAcademicElective, new("weights.SHS.core", new(20, 50, 30), GradingSources.Table10)),
        Row(
            LearningAreaGroup.ShsArtsSportsHealth,
            new("weights.SHS.arts_sports_health", new(20, 60, 20), GradingSources.Table10Draft, RowNotSeen)),
        new(
            LearningAreaGroup.ShsFieldArtsCreative,
            new("weights.SHS.field_apprentice_creative", new(15, 70, 15), GradingSources.Table10),
            TermExamOnly),
        Row(LearningAreaGroup.ShsTechPro, new("weights.SHS.techpro", new(15, 65, 20), GradingSources.Table10Draft, RowNotSeen)),
        new(
            LearningAreaGroup.ShsResearchDesign,
            new("weights.SHS.research_design", new(40, 60, 0), GradingSources.Table10),
            null),
        new(
            LearningAreaGroup.ShsWorkImmersion,
            new("weights.SHS.work_immersion", new(20, 80, 0), GradingSources.Table10),
            null),
    ];

    private static SubjectWeights Row(LearningAreaGroup group, Setting<ComponentWeights> weights) => new(group, weights, UsualSplit);
}
