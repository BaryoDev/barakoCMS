using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

internal static class DescriptiveRules
{
    public static DescriptiveGrading For(GradeLevel gradeLevel) => new(
        gradeLevel.Value == 0
            ? new("ratings.K", KindergartenRatings, GradingSources.Table7)
            : new("ratings.G1-G3", GradeRatings, GradingSources.Table8),
        gradeLevel.Value == 0
            ? new("ratedBy.K", RatedBy.DevelopmentalDomain, GradingSources.Table7, "The list of developmental domains was not found.")
            : new("ratedBy.G1-G3", RatedBy.LearningArea, GradingSources.Table8),
        new(
            "ks1.yearEndRating",
            true,
            GradingSources.NotFound,
            "Whether there is a year-end rating, and how three term ratings lead to it, was not found."),
        new(
            "ks1.numericEquivalent",
            true,
            GradingSources.AnnexC,
            "That a range of numbers is given only when formally required was seen in search results."),
        new("ks1.retention", true, GradingSources.KeyStageOneRetention));

    private static IReadOnlyList<DescriptiveRating> KindergartenRatings { get; } =
    [
        new("CO", "Consistent", "Palagiang Naipapakita", null),
        new("DV", "Developing", "Umuusbong", null),
        new("BG", "Beginning", "Nagsisimula", null),
    ];

    private static IReadOnlyList<DescriptiveRating> GradeRatings { get; } =
    [
        new("A", "Advancing", "Namumukod-tangi", new(90, 100)),
        new("B", "Benchmarking", "Napamamalas", new(80, 89)),
        new("C", "Connecting", "Natutungo", new(75, 79)),
        new("D", "Developing", "Napauunlad", new(65, 74)),
        new("E", "Emerging", "Nagsisimula", new(0, 64)),
    ];
}
