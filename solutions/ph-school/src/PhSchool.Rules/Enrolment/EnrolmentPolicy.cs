using PhSchool.Rules.Model;

namespace PhSchool.Rules.Enrolments;

/// <summary>How the learner comes to the school this year. Decides which documents are asked for.</summary>
public enum LearnerOrigin
{
    New,
    Continuing,
    TransferredIn,
    Returning,
}

/// <summary>
/// One document the school asks for. It is checked from the step <see cref="NeededFor"/> onwards. A missing
/// document stops the step, or only shows as a flag when <see cref="Blocks"/> is false. An empty
/// <see cref="GradeLevels"/> or <see cref="Origins"/> means all of them.
/// </summary>
public sealed record DocumentRequirement(
    string Code,
    string Name,
    EnrolmentStatus NeededFor,
    bool Blocks,
    IReadOnlyList<GradeLevel> GradeLevels,
    IReadOnlyList<LearnerOrigin> Origins,
    RuleSource Source)
{
    public bool AppliesTo(GradeLevel gradeLevel, LearnerOrigin origin) =>
        (GradeLevels.Count == 0 || GradeLevels.Contains(gradeLevel)) && (Origins.Count == 0 || Origins.Contains(origin));
}

/// <summary>The date ages are counted on. The rules report the age and never judge it.</summary>
public sealed record AgeCutOff(DateOnly Date, RuleSource Source);

/// <summary>What one school decides for one school year.</summary>
public sealed record EnrolmentPolicy(
    SchoolYear SchoolYear,
    IReadOnlyList<DocumentRequirement> Documents,
    AgeCutOff AgeCutOff);
