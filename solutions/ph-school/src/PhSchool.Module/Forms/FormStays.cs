using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Enrolments;

namespace PhSchool.Module.Forms;

/// <summary>Who was in a section and when, also of those who are in another one now.</summary>
internal sealed class FormStays(SchoolEntries entries, SectionRoster roster)
{
    public async Task<IReadOnlyList<Content>> EverHereAsync(Guid section, CancellationToken ct)
    {
        var listed = await roster.EnrolmentsAsync(section, ct);
        return [.. listed.Here, .. listed.Moved];
    }

    public async Task<IReadOnlyList<MonthStay>> OfSectionAsync(Guid section, CancellationToken ct)
    {
        var enrolments = await EverHereAsync(section, ct);
        var learners = await entries.TargetsAsync(enrolments, "Learner", ct);
        return Of(section, enrolments, [.. (await entries.EnrolmentsAsync(enrolments, ct)).Select(e => new SectionMember(e, SchoolMapper.ToLearner(learners[Guid.Parse(e.LearnerId)])))]);
    }

    /// <param name="section">The section.</param>
    /// <param name="enrolments">The entries of the enrolments.</param>
    /// <param name="members">The same enrolments in the same order, with their learners.</param>
    public static IReadOnlyList<MonthStay> Of(Guid section, IReadOnlyList<Content> enrolments, IReadOnlyList<SectionMember> members) =>
    [
        .. from pair in enrolments.Select(e => new EntryReader(e, SchoolTypes.Enrolment)).Zip(members)
           let transferred = pair.First.RequiredChoice("Origin", Choices.Origins) == LearnerOrigin.TransferredIn
           from stay in SectionMoves.StaysIn(pair.First, section, pair.Second.Enrolment.LeftOn)
           select new MonthStay(pair.Second, stay.First, stay.Last, transferred && !stay.FromAnother, stay.FromAnother, stay.ToAnother),
    ];
}
