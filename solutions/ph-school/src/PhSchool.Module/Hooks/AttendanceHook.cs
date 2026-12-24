using barakoCMS.Core.Interfaces;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>Attendance is taken by the adviser of the section the learner is in, until every class of the section locked the term.</summary>
internal sealed class AttendanceHook(IDocumentSession session, TimeProvider clock) : SchoolHook
{
    public const string TermIsClosed = "Every class of this section locked this term, so its attendance stays as it is. One of them has to be reopened first.";

    private readonly SchoolEntries _entries = new(session);

    public override string ContentType => SchoolTypes.AttendanceDay;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var section = await FollowAsync(context, entry, "Section", SchoolTypes.Section, ct);
        if (section.Reference("Adviser") != context.UserId)
        {
            return ["Only the adviser of this section may take its attendance."];
        }

        var day = entry.RequiredDate("Day");
        var errors = Moved(context, entry, "Enrolment", "Day").Concat(Clearing.Apply(context, entry, clock.Now(), "Mark")).ToList();
        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        if (enrolment.Reference("Section") != section.EntryId && !(day < SectionMoves.LeftOn(enrolment, section.EntryId)))
        {
            errors.Add("The learner is not in this section.");
        }

        await TermStates.HoldSectionAsync(session, section.EntryId, ct);
        if (await TermStates.IsClosedAsync(_entries, section, day, ct))
        {
            errors.Add(TermIsClosed);
        }

        return errors;
    }
}
