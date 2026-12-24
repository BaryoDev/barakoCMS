#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

/// <summary>Every grading rule of one grade level in one school year. Exactly one of the two systems is set.</summary>
public sealed record GradingPolicy(
    SchoolYear SchoolYear,
    GradeLevel GradeLevel,
    PolicyAdoption Adoption,
    Setting<GradingSystem> System,
    NumericalGrading? Numerical,
    DescriptiveGrading? Descriptive,
    AwardRules Awards,
    AbsenceRules Absences)
{
    public Setting<int> Terms { get; init; } = SchoolCalendars.ThreeTerms;

    public IReadOnlyList<Setting> Settings() =>
    [
        System,
        Terms,
        .. Numerical?.Settings() ?? [],
        .. Descriptive?.Settings() ?? [],
        .. Awards.Settings(),
        .. Absences.Settings(),
    ];
}

/// <summary>Percentages of the term grade. They add up to 100.</summary>
public sealed record ComponentWeights(int WrittenWorks, int PerformanceTasks, int Examinations)
{
    public int Of(GradeComponent component) => component switch
    {
        GradeComponent.WrittenWorks => WrittenWorks,
        GradeComponent.PerformanceTasks => PerformanceTasks,
        GradeComponent.Examinations => Examinations,
        _ => throw new ArgumentOutOfRangeException(nameof(component)),
    };
}

/// <summary>Percentages inside the examinations. They add up to 100.</summary>
public sealed record ExamSplit(int FirstSummative, int SecondSummative, int TermExam);

/// <param name="ExamSplit">Null for a group that has no examinations.</param>
public sealed record SubjectWeights(
    LearningAreaGroup Group,
    Setting<ComponentWeights> Weights,
    Setting<ExamSplit>? ExamSplit);

public sealed record DescriptorBand(string English, string Filipino, int Lowest, int Highest, string Meaning);

/// <summary>A learning area graded in parts that counts once in the general average and in promotion.</summary>
public sealed record CompositeArea(string Name, IReadOnlyList<string> Parts, IReadOnlyList<string> OtherNames);

public sealed record MissingScoreRules(
    Setting<ScoreTreatment> Blank,
    Setting<ScoreTreatment> Excused,
    Setting<ScoreTreatment> Zero,
    Setting<ScoreTreatment> EmptyComponent)
{
    public IReadOnlyList<Setting> Settings() => [Blank, Excused, Zero, EmptyComponent];
}

/// <summary>How many scores a term usually has. Another number is a warning, never a stop.</summary>
public sealed record ExpectedScores(int FewestWritten, int MostWritten, int FewestPerformance, int MostPerformance);

public sealed record PromotionRules(
    Setting<int> MostFailedForRemedial,
    Setting<int> BackSubjectsPerTerm,
    Setting<bool> RemedialGradeIsRounded,
    Setting<bool> RemedialGradeEntersGeneralAverage,
    Setting<bool> RetentionNeedsSchoolHead,
    Setting<bool> PrerequisiteBlocks)
{
    public IReadOnlyList<Setting> Settings() =>
    [
        MostFailedForRemedial, BackSubjectsPerTerm, RemedialGradeIsRounded, RemedialGradeEntersGeneralAverage,
        RetentionNeedsSchoolHead, PrerequisiteBlocks,
    ];
}

/// <param name="Weights">Empty when the weights for this year are not held here. <c>NoWeightsBecause</c> then says why.</param>
/// <param name="ExpectedScores">Guidance only. Null where the teacher decides.</param>
/// <param name="Formulas">Rules that are steps and not values, in words, so that each one still names its source.</param>
/// <param name="Transmutation">A null value means the initial grade is only rounded.</param>
public sealed record NumericalGrading(
    IReadOnlyDictionary<LearningAreaGroup, SubjectWeights> Weights,
    string? NoWeightsBecause,
    Setting<TransmutationTable?> Transmutation,
    Setting<IntermediateRounding> IntermediateRounding,
    Setting<HalfRounding> HalfRounding,
    Setting<int> MinimumGrade,
    Setting<FloorPlace> FloorPlace,
    Setting<IReadOnlyList<DescriptorBand>> Descriptors,
    Setting<int> PassMark,
    Setting<bool> PartYearUsesTermsTaught,
    MissingScoreRules MissingScores,
    Setting<ExpectedScores>? ExpectedScores,
    IReadOnlyList<Setting<string>> Formulas,
    Setting<IReadOnlyList<CompositeArea>> CompositeAreas,
    Setting<CompositeOrder> CompositeOrder,
    Setting<GeneralAverageMethod> GeneralAverage,
    Setting<bool>? UnitsMustBeEntered,
    PromotionRules Promotion,
    Setting<bool> OutsideGradesAreUsedAsGiven)
{
    public IReadOnlyList<Setting> Settings() =>
    [
        .. Weights.Values.SelectMany(row => new Setting?[] { row.Weights, row.ExamSplit }).OfType<Setting>().DistinctBy(s => s.Key),
        Transmutation, IntermediateRounding, HalfRounding, MinimumGrade, FloorPlace, Descriptors, PassMark, PartYearUsesTermsTaught,
        .. MissingScores.Settings(),
        .. new Setting?[] { ExpectedScores }.OfType<Setting>(),
        .. Formulas,
        CompositeAreas, CompositeOrder, GeneralAverage, OutsideGradesAreUsedAsGiven,
        .. new Setting?[] { UnitsMustBeEntered }.OfType<Setting>(),
        .. Promotion.Settings(),
    ];

    /// <summary>The band of a rounded grade, so no grade falls between two bands.</summary>
    public DescriptorBand DescriptorOf(int grade) =>
        Descriptors.Value.First(band => grade >= band.Lowest && grade <= band.Highest);

    internal bool IsAboutTheFloor(string key) => key == MinimumGrade.Key || key == FloorPlace.Key;

    internal bool IsAboutRounding(string key) =>
        key == HalfRounding.Key || key == IntermediateRounding.Key || key == Promotion.RemedialGradeIsRounded.Key;

    internal int Floored(FloorPlace here, int grade) =>
        FloorPlace.Value == here ? Math.Max(grade, MinimumGrade.Value) : grade;
}

/// <param name="Equivalent">The numbers this rating stands for on a transfer paper, or null when it has none.</param>
public sealed record DescriptiveRating(string Code, string English, string Filipino, GradeRange? Equivalent);

public readonly record struct GradeRange(int Lowest, int Highest);

public enum RatedBy
{
    LearningArea,
    DevelopmentalDomain,
}

public sealed record DescriptiveGrading(
    Setting<IReadOnlyList<DescriptiveRating>> Ratings,
    Setting<RatedBy> RatedBy,
    Setting<bool> AdviserChoosesYearEnd,
    Setting<bool> EquivalentsOnlyWhenRequired,
    Setting<bool> RetentionIsARecordedDecision)
{
    public IReadOnlyList<Setting> Settings() =>
        [Ratings, RatedBy, AdviserChoosesYearEnd, EquivalentsOnlyWhenRequired, RetentionIsARecordedDecision];

    public DescriptiveRating? Find(string code) =>
        Ratings.Value.FirstOrDefault(rating => string.Equals(rating.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
}

public sealed record AcademicExcellenceRule(int LowestGeneralAverage, int LowestFinalGrade);

public sealed record AwardRules(
    Setting<AcademicAwards> Availability,
    Setting<AcademicExcellenceRule> AcademicExcellence,
    Setting<int> LearningAreaLowestGrade)
{
    public IReadOnlyList<Setting> Settings() => [Availability, AcademicExcellence, LearningAreaLowestGrade];
}

public enum AbsencePeriod
{
    SchoolYear,
}

public sealed record AbsenceRules(
    Setting<int> LimitPercent,
    Setting<AbsencePeriod> Period,
    Setting<bool> FailsAutomatically,
    Setting<bool> ExcusedAbsencesCount,
    Setting<int> WarningAfterAbsences)
{
    public IReadOnlyList<Setting> Settings() =>
        [LimitPercent, Period, FailsAutomatically, ExcusedAbsencesCount, WarningAfterAbsences];
}
