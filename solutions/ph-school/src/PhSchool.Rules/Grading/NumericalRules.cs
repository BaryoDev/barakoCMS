using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

/// <summary>The numerical rules as the sources give them, before the school answers any open question.</summary>
internal static class NumericalRules
{
    public static NumericalGrading For(
        SchoolYear schoolYear,
        GradeLevel gradeLevel,
        SchoolChoices? choices,
        ApprovedChanges? changes,
        PolicyAdoption adoption)
    {
        bool oldWeights = schoolYear.StartYear == 2026 && gradeLevel.Value == 12;
        NumericalGrading asWritten = new(
            oldWeights ? new Dictionary<LearningAreaGroup, SubjectWeights>() : WeightTable.For(gradeLevel),
            oldWeights
                ? "Grade 12 in school year 2026-2027 still used the weights of DepEd Order 8, s. 2015, which are not held here."
                : null,
            schoolYear.StartYear == 2026
                ? new("transmutation.SY2026-27", TransmutationTable.For2026, GradingSources.OldTransmutation)
                : new("transmutation", null, GradingSources.ZeroBased),
            IntermediateRoundingRule,
            HalfRoundingRule,
            MinimumGrade,
            FloorPlaceRule,
            new("descriptors.numeric", Bands, GradingSources.Table11),
            PassMark,
            PartYearSubjects,
            MissingScores,
            gradeLevel.Value >= 4 ? new("scores.expected", new ExpectedScores(3, 5, 2, 3), GradingSources.ScoreCounts) : null,
            Formulas,
            Composites,
            CompositeOrderRule,
            gradeLevel.Value >= 11
                ? new("ga.SHS", GeneralAverageMethod.WeightedByUnits, GradingSources.GeneralAverage)
                : new("ga.G3-G10", GeneralAverageMethod.SimpleMean, GradingSources.GeneralAverage),
            gradeLevel.Value >= 11
                ? new("shs.units", true, GradingSources.NotFound, "The units of each subject are in DepEd Order 017, s. 2026, Annex E, which was not read.")
                : null,
            PromotionFor(gradeLevel),
            OutsideGrades);
        return Apply(asWritten, choices, changes, adoption);
    }

    private static Setting<IntermediateRounding> IntermediateRoundingRule { get; } = new(
        "rounding.intermediate",
        IntermediateRounding.None,
        GradingSources.NotFound,
        "Whether percentages and weighted scores are rounded to two decimals first was not found.");

    private static Setting<HalfRounding> HalfRoundingRule { get; } = new(
        "rounding.half",
        HalfRounding.Up,
        GradingSources.NotFound,
        "The sources say only the nearest whole number. What an exact half does was not found.");

    private static Setting<int> MinimumGrade { get; } = new(
        "reportCard.minimumGrade",
        60,
        GradingSources.MinimumGrade,
        "The lowest grade of 60 was seen only in search results, not in the order.");

    private static Setting<FloorPlace> FloorPlaceRule { get; } = new(
        "reportCard.minimumGradePlace",
        FloorPlace.TermGrade,
        GradingSources.NotFound,
        "Whether 60 holds for the term grade, the final grade or only the printed card was not found.");

    private static Setting<int> PassMark { get; } = new(
        "pass.mark",
        75,
        GradingSources.ZeroBased,
        "75 is in the sources. That it is tested on the rounded grade is read from the definition.");

    private static Setting<bool> PartYearSubjects { get; } = new(
        "finalGrade.partYearSubject",
        true,
        GradingSources.NotFound,
        "How a subject taught in fewer than three terms is averaged was not found.");

    private static Setting<bool> OutsideGrades { get; } = new(
        "transferee.outsideGrade",
        true,
        GradingSources.NotFound,
        "How a term grade from another school enters the final grade was not found. It is averaged as it was given.");

    private static Setting<CompositeOrder> CompositeOrderRule { get; } = new(
        "mapeh.order",
        CompositeOrder.TermsFirst,
        GradingSources.NotFound,
        "Whether the parts are averaged each term or only at the end of the year was not found.");

    private static NumericalGrading Apply(
        NumericalGrading rules, SchoolChoices? choices, ApprovedChanges? changes, PolicyAdoption adoption)
    {
        RuleSource approved = new(
            $"Regional Office approval {adoption.ApprovalNumber}", null, adoption.ApprovedOn, RuleStatus.SchoolPolicy);
        return rules with
        {
            Weights = Changed(rules.Weights, changes?.Weights, approved),
            NoWeightsBecause = changes?.Weights is null ? rules.NoWeightsBecause : null,
            PassMark = Pick(rules.PassMark, changes?.PassMark, approved),
            IntermediateRounding = Pick(rules.IntermediateRounding, choices?.IntermediateRounding, GradingSources.SchoolChoice),
            HalfRounding = Pick(rules.HalfRounding, choices?.HalfRounding, GradingSources.SchoolChoice),
            FloorPlace = Pick(rules.FloorPlace, choices?.FloorPlace, GradingSources.SchoolChoice),
            CompositeOrder = Pick(rules.CompositeOrder, choices?.CompositeOrder, GradingSources.SchoolChoice),
            Promotion = rules.Promotion with
            {
                RemedialGradeIsRounded = Pick(
                    rules.Promotion.RemedialGradeIsRounded, choices?.RemedialGradeIsRounded, GradingSources.SchoolChoice),
            },
        };
    }

    private static Setting<T> Pick<T>(Setting<T> setting, T? chosen, RuleSource source)
        where T : struct =>
        chosen is T value ? setting.Choose(value, source) : setting;

    private static IReadOnlyDictionary<LearningAreaGroup, SubjectWeights> Changed(
        IReadOnlyDictionary<LearningAreaGroup, SubjectWeights> weights,
        IReadOnlyDictionary<LearningAreaGroup, ComponentWeights>? changes,
        RuleSource approved)
    {
        if (changes is null)
        {
            return weights;
        }

        Dictionary<LearningAreaGroup, SubjectWeights> result = new(weights);
        foreach ((LearningAreaGroup group, ComponentWeights changed) in changes)
        {
            Setting<ExamSplit>? split = changed.Examinations == 0
                ? null
                : weights.GetValueOrDefault(group)?.ExamSplit ?? WeightTable.UsualSplit;
            result[group] = new SubjectWeights(group, new($"weights.changed.{group}", changed, approved), split);
        }

        return result;
    }

    private static IReadOnlyList<DescriptorBand> Bands { get; } =
    [
        new("Advancing", "Namumukod-tangi", 90, 100, "Consistently demonstrates skills and understanding that meet or exceed standards"),
        new("Benchmarking", "Napamamalas", 80, 89, "Demonstrates expected grade-level skills competently and independently"),
        new("Connecting", "Natutungo", 75, 79, "Sufficient understanding with occasional guidance"),
        new("Developing", "Napauunlad", 65, 74, "Partial understanding; needs targeted support"),
        new("Emerging", "Nagsisimula", 0, 64, "Does not yet demonstrate foundational skills; needs intensive support"),
    ];

    private static IReadOnlyList<Setting<string>> Formulas { get; } =
    [
        new("ps.formula", "total raw score over total highest possible score, for each component", GradingSources.AnnexD),
        new("ws.formula", "percentage score times weight, and the initial grade is their sum", GradingSources.AnnexD),
        new("termGrade", "the initial grade rounded once to a whole number", GradingSources.Definitions),
        new("finalGrade", "the average of the rounded term grades, rounded to a whole number", GradingSources.Definitions),
        new("composite.pass", "the final grade of the whole area decides, even when a part failed", GradingSources.CompositeAreas),
    ];

    private static MissingScoreRules MissingScores { get; } = new(
        new("score.blank", ScoreTreatment.HoldTheTerm, GradingSources.NotFound, "No source says what a blank score does."),
        new("score.excused", ScoreTreatment.LeaveOut, GradingSources.NotFound, "No source says how an excused score counts."),
        new("score.zero", ScoreTreatment.CountAsEntered, GradingSources.NotFound, "No source mentions a score of zero."),
        new(
            "score.emptyComponent",
            ScoreTreatment.HoldTheTerm,
            GradingSources.NotFound,
            "No source says what happens to the weight of a component with no score in it."));

    private static Setting<IReadOnlyList<CompositeArea>> Composites { get; } = new(
        "mapeh.parts",
        [
            new("MAPEH", ["Music and Arts", "PE and Health"], []),
            new("Effective Communication", [], ["Mabisang Komunikasyon", "Mabisang Komunikasyon/Effective Communication"]),
        ],
        GradingSources.CompositeAreas,
        "Whether MAPEH has two parts or four, and the parts of Effective Communication, were not seen in the order.");

    private static PromotionRules PromotionFor(GradeLevel gradeLevel) => new(
        new("promotion.maxFailedForRemedial", 2, GradingSources.Promotion),
        new("conditional", 1, GradingSources.Promotion),
        new(
            "rfg.formula",
            true,
            GradingSources.Promotion,
            "The average of the final grade and the remedial mark is in the sources. Whether it is rounded was not found."),
        new(
            "rfg.inGeneralAverage",
            false,
            GradingSources.NotFound,
            "Whether the recomputed grade changes the general average was not found. The issued average stays."),
        gradeLevel.Value <= 3
            ? new("retained.G3", true, GradingSources.NotFound, "Whether the rule that protects Key Stage 1 learners from retention covers this grade was not found.")
            : new("retained", false, GradingSources.Promotion),
        new("shs.prerequisite", gradeLevel.Value >= 11, GradingSources.Promotion));
}
