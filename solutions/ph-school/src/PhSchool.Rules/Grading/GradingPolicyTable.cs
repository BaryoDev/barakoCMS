using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

/// <summary>
/// The grading rules by school year and grade level. A year or a grade that is not here has no answer. It
/// never falls back to another year.
/// </summary>
public static class GradingPolicyTable
{
    public const int FirstYear = 2026;
    public const int LastYear = 2028;

    public static Answer<GradingPolicy> For(
        SchoolYear schoolYear,
        GradeLevel gradeLevel,
        PolicyAdoption? adoption = null,
        SchoolChoices? choices = null,
        ApprovedChanges? changes = null)
    {
        if (schoolYear.StartYear is < FirstYear or > LastYear)
        {
            return Answer<GradingPolicy>.Refused(
                $"No grading policy is on file for school year {schoolYear}. It is held for {FirstYear}-{FirstYear + 1} to {LastYear}-{LastYear + 1}.");
        }

        PolicyAdoption adopted = adoption ?? PolicyAdoption.AsWritten;
        if ((adopted.Problem(changes) ?? changes?.Problem()) is string problem)
        {
            return Answer<GradingPolicy>.Refused(problem);
        }

        bool descriptive = IsDescriptive(schoolYear, gradeLevel);
        return Answer<GradingPolicy>.Given(new GradingPolicy(
            schoolYear,
            gradeLevel,
            adopted,
            new Setting<GradingSystem>(
                gradeLevel.Value switch
                {
                    0 => "system.K",
                    <= 3 => $"system.G{gradeLevel.Value}",
                    _ => "system.G4-G12",
                },
                descriptive ? GradingSystem.Descriptive : GradingSystem.Numerical,
                gradeLevel.Value >= 4 ? GradingSources.ZeroBased : GradingSources.SystemByGrade),
            descriptive ? null : NumericalRules.For(schoolYear, gradeLevel, choices, changes, adopted),
            descriptive ? DescriptiveRules.For(gradeLevel) : null,
            AwardsFor(gradeLevel, descriptive),
            Absences));
    }

    /// <summary>Kindergarten and Grade 1 changed first, and one more grade follows each year up to Grade 3.</summary>
    private static bool IsDescriptive(SchoolYear schoolYear, GradeLevel gradeLevel)
    {
        int lastDescriptiveGrade = schoolYear.StartYear switch
        {
            2026 => 1,
            2027 => 2,
            2028 => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(schoolYear)),
        };
        return gradeLevel.Value <= lastDescriptiveGrade;
    }

    private static AwardRules AwardsFor(GradeLevel gradeLevel, bool descriptive)
    {
        Setting<AcademicAwards> availability = (gradeLevel.Value, descriptive) switch
        {
            ( >= 4, _) => new("award.G4-G12", AcademicAwards.Given, GradingSources.AcademicExcellence),
            (_, false) => new("award.G3", AcademicAwards.SchoolChoice, GradingSources.KeyStageOneAwards),
            _ => new("award.K-G2", AcademicAwards.NotGiven, GradingSources.KeyStageOneAwards),
        };
        return new AwardRules(
            availability,
            new(
                "award.academicExcellence",
                new AcademicExcellenceRule(90, 80),
                GradingSources.AcademicExcellence,
                "The numbers are in the sources. That the rounded general average is tested is read from the definition."),
            new("award.subject", 90, GradingSources.Table13));
    }

    private static AbsenceRules Absences { get; } = new(
        new("absence.limit", 20, GradingSources.AbsenceLimit),
        new(
            "absence.period",
            AbsencePeriod.SchoolYear,
            GradingSources.NotFound,
            "Whether the limit counts the whole school year, a term or one subject was not seen in the order."),
        new(
            "absence.effect",
            false,
            GradingSources.NotFound,
            "Some sources say a learner over the limit shall fail, others say may. The school head decides here."),
        new(
            "absence.excused",
            true,
            GradingSources.NotFound,
            "How excused absences and lateness count was not found. Every recorded absence counts here."),
        new("absence.earlyWarning", 12, GradingSources.AbsenceWarning));
}
