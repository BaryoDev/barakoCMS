using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Modules;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;

namespace PhSchool.Module.Features.Enrolments.UndoCompletion;

/// <summary>
/// POST /api/schools/enrolments/{id}/undo-completion. Opens an enrolment that was completed by mistake again.
/// <see cref="EnrolmentHook"/> refuses it when the learner has an enrolment for a later year.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, IContentTransitioner transitioner) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/schools/enrolments/{id}/undo-completion");
        Definition.RequireCapability(SchoolCapabilities.UndoCompletion);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Enrolment, req.Id, ct) is not { } entry || !User.TryGetUserId(out var userId))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var result = await transitioner.TransitionAsync(
            entry, EnrolmentMoves.UndoCompletion, ContentTransitionActor.ForUser(userId),
            new ContentTransitionOptions { Data = new Dictionary<string, object> { [EnrolmentMoves.UndoReason] = req.Reason.Trim() } }, ct);
        if (!result.Succeeded)
        {
            result.Errors.ToList().ForEach(e => AddError(e));
            ThrowIfAnyErrors(StepRefusal.StatusOf(result.Outcome));
        }

        await Send.OkAsync(new Response(entry.Id, entry.LifecycleState!), ct);
    }
}
