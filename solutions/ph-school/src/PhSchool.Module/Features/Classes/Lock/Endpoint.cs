using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Classes.Lock;

/// <summary>POST /api/schools/classes/{id}/terms/{termId}/lock. After it nothing changes the grades of this class in this term.</summary>
internal sealed class Endpoint(TermSteps steps) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/schools/classes/{id}/terms/{termId}/lock");
        Definition.RequireCapability(SchoolCapabilities.LockTerm);
        Description(b => b.Accepts<Request>("*/*"));
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var step = await steps.TakeAsync(HttpContext, SchoolTypes.TermLock, req.Id, req.TermId, null, ct);
        if (step.Answer is null && step.Errors.Count == 0)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        step.Errors.ToList().ForEach(e => AddError(e));
        ThrowIfAnyErrors(step.Status);
        await Send.OkAsync(step.Answer!, ct);
    }
}
