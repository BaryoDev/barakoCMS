using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Learners.ReleaseCheck;

/// <summary>
/// GET /api/schools/learners/{id}/release. Whether an unpaid amount is a reason to withhold this learner's
/// report card or transfer papers. It is advice for the person at the counter: nothing in this module
/// holds a record back.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, ReleaseAdvice advice) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/learners/{id}/release");
        Definition.RequireCapability(SchoolCapabilities.ReadLearnerRecord);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Learner, req.Id, ct) is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var (response, problems) = await advice.ForAsync(req.Id, ct);
            problems.ToList().ForEach(p => AddError(p));
            ThrowIfAnyErrors(409);
            await Send.OkAsync(response!, ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }
}
