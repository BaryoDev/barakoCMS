using barakoCMS.Core.Interfaces;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>Attendance is taken by the adviser of the section the learner is in.</summary>
internal sealed class AttendanceHook : SchoolHook
{
    public override string ContentType => SchoolTypes.AttendanceDay;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var section = await FollowAsync(context, entry, "Section", SchoolTypes.Section, ct);
        if (section.Reference("Adviser") != context.UserId)
        {
            return ["Only the adviser of this section may take its attendance."];
        }

        entry.RequiredDate("Day");
        var errors = Moved(context, entry, "Enrolment", "Day").ToList();
        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        if (enrolment.Reference("Section") != section.EntryId)
        {
            errors.Add("The learner is not in this section.");
        }

        return errors;
    }
}
