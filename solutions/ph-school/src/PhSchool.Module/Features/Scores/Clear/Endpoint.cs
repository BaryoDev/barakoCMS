using barakoCMS.Infrastructure.Auth;
using Marten;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Scores.Clear;

/// <summary>POST /api/schools/scores/{id}/clear. A cleared score is a missing score and never a zero.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolWriter writer, IDocumentSession session) : ClearEndpoint(SchoolTypes.Score, caller, writer, session)
{
    public override void Configure()
    {
        Post("/api/schools/scores/{id}/clear");
        Definition.RequireCapability(SchoolCapabilities.RecordGrades);
    }
}
