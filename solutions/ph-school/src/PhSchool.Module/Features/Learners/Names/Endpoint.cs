using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Learners.Names;

/// <summary>GET /api/schools/learners/names?ids=. Names for lists of records that hold only an id, such as grants and billing lines.</summary>
internal sealed class Endpoint(LearnerNames names) : Endpoint<Request, IReadOnlyList<NamedLearner>>
{
    public override void Configure()
    {
        Get("/api/schools/learners/names");
        Definition.RequireCapability(SchoolCapabilities.FindAnyLearner);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        try
        {
            var found = await names.OfAsync(User, req.Ids, ct);
            await Send.OkAsync([.. req.Ids.Distinct().Where(found.ContainsKey).Select(id => new NamedLearner(id, found[id]))], ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }
}
