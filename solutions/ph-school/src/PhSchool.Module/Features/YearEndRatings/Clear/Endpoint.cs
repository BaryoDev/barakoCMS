using barakoCMS.Infrastructure.Auth;
using Marten;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.YearEndRatings.Clear;

/// <summary>POST /api/schools/year-end-ratings/{id}/clear. The same as for the rating of a term.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolWriter writer, IDocumentSession session) : ClearEndpoint(SchoolTypes.YearEndRating, caller, writer, session)
{
    public override void Configure()
    {
        Post("/api/schools/year-end-ratings/{id}/clear");
        Definition.RequireCapability(SchoolCapabilities.RecordGrades);
    }
}
