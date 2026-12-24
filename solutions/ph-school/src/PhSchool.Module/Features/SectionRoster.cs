using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features;

/// <summary>The enrolments a section lists, those in it and those who are in another one now.</summary>
internal sealed record SectionEnrolments(IReadOnlyList<Content> Here, IReadOnlyList<Content> Moved);

/// <summary>
/// Who is in a section. A learner who left stays on the list, since their scores are still in the record: one who
/// left the school with that status, and one who went to another section as moved, with the day.
/// </summary>
internal sealed class SectionRoster(SchoolEntries entries)
{
    private static readonly EnrolmentStatus[] OnTheList =
        [EnrolmentStatus.Enrolled, EnrolmentStatus.Completed, EnrolmentStatus.TransferredOut, EnrolmentStatus.Dropped];

    /// <summary>By name, those who moved at the end.</summary>
    public async Task<IReadOnlyList<SectionMember>> OfAsync(Guid section, CancellationToken ct)
    {
        var listed = await EnrolmentsAsync(section, ct);
        return [.. await HereAsync(section, listed, ct), .. await MovedAsync(section, listed, ct)];
    }

    public async Task<SectionEnrolments> EnrolmentsAsync(Guid section, CancellationToken ct)
    {
        var here = (await entries.PointingAtAsync(SchoolTypes.Enrolment, "Section", section, SchoolEntries.MostInASection, ct)).Where(IsListed).ToList();
        // A move made before moves were written down is still known by what the classes have about the learner.
        Guid[] classes = [.. (await entries.PointingAtAsync(SchoolTypes.Class, "Section", section, SchoolEntries.MostPerLearner, ct)).Select(c => c.Id)];
        var recorded = (await entries.RecordsOfClassesAsync("Class", classes, ct)).Select(r => r.Enrolment).Except(here.Select(e => e.Id));
        var moved = (await entries.LoadAsync(recorded, ct)).Values
            .Concat(await entries.MovedFromAsync(section, ct))
            .DistinctBy(e => e.Id)
            .Where(e => e.ContentType == SchoolTypes.Enrolment && IsListed(e) && new EntryReader(e, SchoolTypes.Enrolment).Reference("Section") != section);
        return new SectionEnrolments(here, [.. moved]);
    }

    public async Task<IReadOnlyList<SectionMember>> HereAsync(Guid section, SectionEnrolments listed, CancellationToken ct) =>
        await ReadAsync(
            listed.Here,
            (entry, enrolment, learner) => new SectionMember(enrolment, learner)
            {
                GoneOn = enrolment.LeftOn, Stays = SectionMoves.StaysIn(new EntryReader(entry, SchoolTypes.Enrolment), section),
            },
            ct);

    public async Task<IReadOnlyList<SectionMember>> MovedAsync(Guid section, SectionEnrolments listed, CancellationToken ct) =>
        await ReadAsync(
            listed.Moved,
            (entry, enrolment, learner) =>
            {
                var read = new EntryReader(entry, SchoolTypes.Enrolment);
                return new SectionMember(enrolment, learner) { Moved = true, GoneOn = SectionMoves.LeftOn(read, section), Stays = SectionMoves.StaysIn(read, section) };
            },
            ct);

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

    private static bool IsListed(Content enrolment) => OnTheList.Any(s => s.ToString() == enrolment.LifecycleState);

    private async Task<IReadOnlyList<SectionMember>> ReadAsync(IReadOnlyList<Content> found, Func<Content, Enrolment, Learner, SectionMember> make, CancellationToken ct)
    {
        var learners = await entries.TargetsAsync(found, "Learner", ct);
        var enrolments = await entries.EnrolmentsAsync(found, ct);
        return
        [
            .. found.Zip(enrolments, (entry, enrolment) => make(entry, enrolment, SchoolMapper.ToLearner(learners[Guid.Parse(enrolment.LearnerId)])))
                .OrderBy(m => PersonNames.Display(m.Learner), FilipinoNameOrder.Instance)
                .ThenBy(m => m.Enrolment.Id, StringComparer.Ordinal),
        ];
    }
}
