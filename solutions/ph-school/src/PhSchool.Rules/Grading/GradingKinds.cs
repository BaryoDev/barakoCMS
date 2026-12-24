namespace PhSchool.Rules.Grading;

public enum GradingSystem
{
    Descriptive,
    Numerical,
}

/// <summary>What happens to a number that is exactly halfway.</summary>
public enum HalfRounding
{
    Up,
    Down,
    ToEven,
}

/// <summary>What happens to percentages, weighted scores and the initial grade before the term grade is rounded.</summary>
public enum IntermediateRounding
{
    None,
    TwoDecimals,
}

/// <summary>Where the lowest grade of a report card comes in.</summary>
public enum FloorPlace
{
    /// <summary>On the rounded term grade, so what is printed is also what is averaged.</summary>
    TermGrade,

    /// <summary>On the rounded final grade only.</summary>
    FinalGrade,

    /// <summary>Only on paper. Every calculation uses the grade that was worked out.</summary>
    PrintedCard,

    Nowhere,
}

public enum CompositeOrder
{
    /// <summary>The parts are averaged each term, then the terms are averaged.</summary>
    TermsFirst,

    /// <summary>Each part gets a final grade, then the parts are averaged.</summary>
    PartsFirst,
}

public enum GeneralAverageMethod
{
    SimpleMean,
    WeightedByUnits,
}

public enum ScoreTreatment
{
    /// <summary>The term grade waits until somebody settles it.</summary>
    HoldTheTerm,

    /// <summary>Left out of the raw total and of the highest possible total.</summary>
    LeaveOut,

    CountAsEntered,
}

public enum AcademicAwards
{
    Given,
    SchoolChoice,
    NotGiven,
}

public enum GradeComponent
{
    WrittenWorks,
    PerformanceTasks,
    Examinations,
}

/// <summary>Learning areas that share one row of weights.</summary>
public enum LearningAreaGroup
{
    Academic,
    Makabansa,
    EppTle,
    Mapeh,
    ShsCore,
    ShsAcademicElective,
    ShsArtsSportsHealth,
    ShsFieldArtsCreative,
    ShsTechPro,
    ShsResearchDesign,
    ShsWorkImmersion,
}
