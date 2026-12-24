using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Sections.Attendance;

/// <summary>GET /api/schools/sections/{id}/attendance?from=2027-07-01&amp;to=2027-07-31. The marks of a section by day, for whoever may read them one by one.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/sections/{id}/attendance");
        Definition.RequireCapability(SchoolCapabilities.ReadClassList);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Section, req.Id, ct) is not { } section
            || await caller.FieldsOfAsync(User, SchoolTypes.AttendanceDay, "Section", section.Id, ct) is not { } shown)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var found = await entries.AttendanceAsync(section.Id, req.From!.Value, req.To!.Value, withCleared: true, ct);
            await Send.OkAsync(
                new Response([.. found.Select(e => ToMark(new EntryReader(e, SchoolTypes.AttendanceDay), shown)).OrderBy(m => m.Day).ThenBy(m => m.EnrolmentId)]), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private static SectionMark ToMark(EntryReader mark, FieldSet shown) => new(
        mark.EntryId, mark.RequiredReference("Enrolment"), mark.RequiredDate("Day"), shown.Allows("Mark") ? mark.RequiredText("Mark") : null,
        shown.Allows("Remarks") ? mark.Text("Remarks") : null, Clearing.IsCleared(mark));
}
