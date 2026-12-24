using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

/// <summary>Names of learning areas and the row of weights each one uses.</summary>
public static class LearningAreas
{
    private static readonly Dictionary<string, LearningAreaGroup> GroupByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["English"] = LearningAreaGroup.Academic,
        ["Filipino"] = LearningAreaGroup.Academic,
        ["Mathematics"] = LearningAreaGroup.Academic,
        ["Math"] = LearningAreaGroup.Academic,
        ["Science"] = LearningAreaGroup.Academic,
        ["Araling Panlipunan"] = LearningAreaGroup.Academic,
        ["AP"] = LearningAreaGroup.Academic,
        ["GMRC"] = LearningAreaGroup.Academic,
        ["Values Education"] = LearningAreaGroup.Academic,
        ["GMRC / Values Education"] = LearningAreaGroup.Academic,
        ["Makabansa"] = LearningAreaGroup.Makabansa,
        ["EPP"] = LearningAreaGroup.EppTle,
        ["TLE"] = LearningAreaGroup.EppTle,
        ["EPP / TLE"] = LearningAreaGroup.EppTle,
        ["MAPEH"] = LearningAreaGroup.Mapeh,
        ["Music and Arts"] = LearningAreaGroup.Mapeh,
        ["PE and Health"] = LearningAreaGroup.Mapeh,
        ["Field Exposure"] = LearningAreaGroup.ShsFieldArtsCreative,
        ["Arts Apprenticeship"] = LearningAreaGroup.ShsFieldArtsCreative,
        ["Creative Production and Innovation"] = LearningAreaGroup.ShsFieldArtsCreative,
        ["Design and Innovation"] = LearningAreaGroup.ShsResearchDesign,
        ["Work Immersion"] = LearningAreaGroup.ShsWorkImmersion,
    };

    public static string NameOf(LearningAreaGroup group) => group switch
    {
        LearningAreaGroup.Academic => "English, Filipino, Mathematics, Science, Araling Panlipunan, GMRC or Values Education",
        LearningAreaGroup.Makabansa => "Makabansa",
        LearningAreaGroup.EppTle => "EPP or TLE",
        LearningAreaGroup.Mapeh => "MAPEH",
        LearningAreaGroup.ShsCore => "senior high core subjects",
        LearningAreaGroup.ShsAcademicElective => "other academic electives",
        LearningAreaGroup.ShsArtsSportsHealth => "arts, sports, health and wellness electives",
        LearningAreaGroup.ShsFieldArtsCreative => "Field Exposure, Arts Apprenticeship, or Creative Production and Innovation",
        LearningAreaGroup.ShsTechPro => "TechPro electives",
        LearningAreaGroup.ShsResearchDesign => "research electives, or Design and Innovation",
        LearningAreaGroup.ShsWorkImmersion => "Work Immersion",
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    /// <summary>
    /// The group of a name the order prints, or null. In senior high only the special subjects are known by
    /// name, because the name of a core subject or an elective does not say which row it uses.
    /// </summary>
    public static LearningAreaGroup? GroupOf(string name, GradeLevel gradeLevel) =>
        GroupByName.TryGetValue(name.Trim(), out LearningAreaGroup group) && IsSeniorHigh(group) == gradeLevel.Value >= 11
            ? group
            : null;

    public static bool IsSeniorHigh(LearningAreaGroup group) => group >= LearningAreaGroup.ShsCore;
}
