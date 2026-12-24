using barakoCMS.Infrastructure.Auth;
using Marten;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Attendance.Clear;

/// <summary>POST /api/schools/attendance/{id}/clear. The learner has no mark for that day afterwards, which is not an absence.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolWriter writer, IDocumentSession session) : ClearEndpoint(SchoolTypes.AttendanceDay, caller, writer, session)
{
    public override void Configure()
    {
        Post("/api/schools/attendance/{id}/clear");
        Definition.RequireCapability(SchoolCapabilities.TakeAttendance);
    }
}
