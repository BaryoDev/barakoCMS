using barakoCMS.Core.Interfaces;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>An enrolment stays with its learner and year, and its section is one of that year and grade level.</summary>
internal sealed class EnrolmentHook : SchoolHook
{
    public override string ContentType => SchoolTypes.Enrolment;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = Moved(context, entry, "Learner", "SchoolYear").ToList();
        if (entry.Reference("Section") is null)
        {
            return errors;
        }

        var section = await FollowAsync(context, entry, "Section", SchoolTypes.Section, ct);
        if (section.RequiredReference("SchoolYear") != entry.RequiredReference("SchoolYear"))
        {
            errors.Add("The section belongs to another school year.");
        }

        if (section.RequiredGradeLevel("GradeLevel") != entry.RequiredGradeLevel("GradeLevel"))
        {
            errors.Add("The section belongs to another grade level.");
        }

        return errors;
    }
}
