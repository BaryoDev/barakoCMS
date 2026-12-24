using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Grading;

/// <summary>What the school recorded about DepEd Order 015, in the words of the rules.</summary>
internal sealed record AdoptedPolicy(PolicyAdoption Adoption, SchoolChoices Choices, ApprovedChanges? Changes)
{
    public static AdoptedPolicy Read(EntryReader policy, IReadOnlyList<EntryReader> weights)
    {
        var changed = weights.ToDictionary(
            w => w.RequiredChoice("WeightGroup", ContentTypes.Choices.WeightGroups),
            w => new ComponentWeights(w.RequiredInt("WrittenWorks"), w.RequiredInt("PerformanceTasks"), w.RequiredInt("Examinations")));
        var passMark = policy.Int("PassMark");
        return new AdoptedPolicy(
            new PolicyAdoption(policy.RequiredChoice("Adoption", ContentTypes.Choices.Adoptions), policy.Text("ApprovalNumber"), policy.Date("ApprovedOn")),
            new SchoolChoices(
                policy.Choice("IntermediateRounding", ContentTypes.Choices.IntermediateRoundings), policy.Choice("HalfRounding", ContentTypes.Choices.HalfRoundings),
                policy.Choice("LowestGradePlace", ContentTypes.Choices.FloorPlaces), policy.Choice("PartsOrder", ContentTypes.Choices.CompositeOrders),
                policy.YesNo("RemedialGradeIsRounded")),
            changed.Count == 0 && passMark is null ? null : new ApprovedChanges(changed.Count == 0 ? null : changed, passMark));
    }
}
