using barakoCMS.Infrastructure.Auth;
using Marten;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Ratings.Clear;

/// <summary>POST /api/schools/ratings/{id}/clear. A cleared rating is a missing one until the entry gets a new code.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolWriter writer, IDocumentSession session) : ClearEndpoint(SchoolTypes.LearningRating, caller, writer, session)
{
    public override void Configure()
    {
        Post("/api/schools/ratings/{id}/clear");
        Definition.RequireCapability(SchoolCapabilities.RecordGrades);
    }
}
