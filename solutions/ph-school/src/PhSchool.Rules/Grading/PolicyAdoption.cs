namespace PhSchool.Rules.Grading;

public enum AdoptionKind
{
    AsWritten,

    /// <summary>Changed by the school with the approval of the DepEd Regional Office.</summary>
    Modified,

    /// <summary>The school has not adopted the order. What it must use instead is an open question.</summary>
    NotAdopted,
}

/// <summary>What a private school decided about DepEd Order 015, s. 2026, which it is encouraged to adopt.</summary>
public sealed record PolicyAdoption(AdoptionKind Kind, string? ApprovalNumber = null, DateOnly? ApprovedOn = null)
{
    public static PolicyAdoption AsWritten { get; } = new(AdoptionKind.AsWritten);

    public static Setting<AdoptionKind> Default { get; } = new(
        "private.binding",
        AdoptionKind.AsWritten,
        GradingSources.Scope,
        "What a private school must use when it does not adopt the order is not known. Ask the Regional Office.");

    public static PolicyAdoption ModifiedWith(string approvalNumber, DateOnly approvedOn) =>
        new(AdoptionKind.Modified, approvalNumber, approvedOn);

    internal string? Problem(ApprovedChanges? changes) => Kind switch
    {
        AdoptionKind.NotAdopted =>
            "The school has not adopted DepEd Order 015, s. 2026. " + Default.OpenQuestion,
        AdoptionKind.Modified when string.IsNullOrWhiteSpace(ApprovalNumber) || ApprovedOn is null =>
            "A modified grading policy needs the number and the date of the Regional Office approval.",
        AdoptionKind.AsWritten when changes is not null =>
            "Weights and the passing mark change only with a Regional Office approval.",
        _ => null,
    };
}

/// <summary>What the Regional Office approved in place of the order. A null leaves the order as written.</summary>
public sealed record ApprovedChanges(
    IReadOnlyDictionary<LearningAreaGroup, ComponentWeights>? Weights = null,
    int? PassMark = null)
{
    internal string? Problem()
    {
        if (PassMark is < 1 or > 100)
        {
            return "A passing mark is 1 to 100.";
        }

        foreach ((LearningAreaGroup group, ComponentWeights weights) in Weights ?? new Dictionary<LearningAreaGroup, ComponentWeights>())
        {
            bool negative = weights.WrittenWorks < 0 || weights.PerformanceTasks < 0 || weights.Examinations < 0;
            if (negative || weights.WrittenWorks + weights.PerformanceTasks + weights.Examinations != 100)
            {
                return $"The weights of {LearningAreas.NameOf(group)} must add up to 100.";
            }
        }

        return null;
    }
}

/// <summary>
/// The school's answers to questions the sources leave open. A null keeps the recommended answer, and the
/// question stays marked open either way.
/// </summary>
public sealed record SchoolChoices(
    IntermediateRounding? IntermediateRounding = null,
    HalfRounding? HalfRounding = null,
    FloorPlace? FloorPlace = null,
    CompositeOrder? CompositeOrder = null,
    bool? RemedialGradeIsRounded = null);
