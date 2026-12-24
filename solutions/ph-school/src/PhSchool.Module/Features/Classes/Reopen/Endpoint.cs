using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Classes.Reopen;

/// <summary>POST /api/schools/classes/{id}/terms/{termId}/reopening. Opens a locked term again, with the reason on record.</summary>
internal sealed class Endpoint(TermSteps steps) : Endpoint<Request, Lock.Response>
{
    public override void Configure()
    {
        Post("/api/schools/classes/{id}/terms/{termId}/reopening");
        Definition.RequireCapability(SchoolCapabilities.ReopenTerm);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var step = await steps.TakeAsync(HttpContext, SchoolTypes.TermReopening, req.Id, req.TermId, req.Reason, ct);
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
