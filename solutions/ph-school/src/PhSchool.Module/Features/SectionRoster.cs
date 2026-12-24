using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features;

/// <summary>Who is in a section. A learner who left stays on the list with that status, since their scores are still in the record.</summary>
internal sealed class SectionRoster(SchoolEntries entries)
{
    private static readonly EnrolmentStatus[] OnTheList =
        [EnrolmentStatus.Enrolled, EnrolmentStatus.Completed, EnrolmentStatus.TransferredOut, EnrolmentStatus.Dropped];

    /// <summary>By name.</summary>
    public async Task<IReadOnlyList<SectionMember>> OfAsync(Guid section, CancellationToken ct)
    {
        var found = await entries.PointingAtAsync(SchoolTypes.Enrolment, "Section", section, SchoolEntries.MostInASection, ct);
        var learners = await entries.TargetsAsync(found, "Learner", ct);
        return
        [
            .. (await entries.EnrolmentsAsync(found, ct))
                .Where(e => OnTheList.Contains(e.Status))
                .Select(e => new SectionMember(e, SchoolMapper.ToLearner(learners[Guid.Parse(e.LearnerId)])))
                .OrderBy(m => PersonNames.Display(m.Learner), FilipinoNameOrder.Instance)
                .ThenBy(m => m.Enrolment.Id, StringComparer.Ordinal),
        ];
    }

    /// <summary>The learners somebody teaches or advises in one year.</summary>
    public async Task<Guid[]> LearnersOfAsync(Guid user, Guid year, CancellationToken ct)
    {
        var sections = await entries.PointingAtAsync(SchoolTypes.Section, "SchoolYear", year, SchoolEntries.MostInASchool, ct);
        var taught = (await entries.PointingAtAsync(SchoolTypes.Class, "Teacher", user, SchoolEntries.MostInASection, ct))
            .Select(c => new EntryReader(c, SchoolTypes.Class).RequiredReference("Section"))
            .ToHashSet();
        Guid[] own = [.. sections.Where(s => taught.Contains(s.Id) || new EntryReader(s, SchoolTypes.Section).Reference("Adviser") == user).Select(s => s.Id)];
        var enrolled = await entries.EnrolmentsAsync(await entries.PointingAtAnyAsync(SchoolTypes.Enrolment, "Section", own, SchoolEntries.MostInASchool, ct), ct);
        return [.. enrolled.Where(e => OnTheList.Contains(e.Status)).Select(e => Guid.Parse(e.LearnerId)).Distinct()];
    }
}
