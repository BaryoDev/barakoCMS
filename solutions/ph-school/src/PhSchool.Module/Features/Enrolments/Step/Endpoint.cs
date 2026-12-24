using System.Globalization;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Enrolments.Step;

/// <summary>
/// POST /api/schools/enrolments/{id}/steps. Moves an enrolment on. The rules are checked by
/// <see cref="EnrolmentHook"/>, so the generic status route answers the same.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, IContentTransitioner transitioner, EnrolmentChecks checks) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/schools/enrolments/{id}/steps");
        Definition.RequireCapability(SchoolCapabilities.TakeEnrolmentStep);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Enrolment, req.Id, ct) is not { } entry || !User.TryGetUserId(out var userId))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var from = Enum.Parse<EnrolmentStatus>(entry.LifecycleState ?? nameof(EnrolmentStatus.Applied));
        if (EnrolmentMoves.Find(from, Enum.Parse<EnrolmentStatus>(req.To)) is not { } move)
        {
            ThrowError($"An enrolment cannot go from {from} to {req.To}.", 409);
            return;
        }

        var result = await transitioner.TransitionAsync(
            entry, move.Name, ContentTransitionActor.ForUser(userId), new ContentTransitionOptions { Data = Data(req, move) }, ct);
        if (!result.Succeeded)
        {
            Refuse(result);
        }

        await Send.OkAsync(new Response(entry.Id, from.ToString(), req.To, Flag.From(checks.Flags)), ct);
    }

    private static Dictionary<string, object> Data(Request req, EnrolmentMove move)
    {
        var data = new Dictionary<string, object>();
        if (move.DateField is { } field && req.On is { } on)
        {
            data[field] = on.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (move.NeedsReason && !string.IsNullOrWhiteSpace(req.Reason))
        {
            data["LeaveReason"] = req.Reason;
        }

        if (req.SectionId is { } section)
        {
            data["Section"] = section.ToString();
        }

        return data;
    }

    private void Refuse(ContentTransitionResult result)
    {
        foreach (var error in result.Errors)
        {
            AddError(error);
        }

        ThrowIfAnyErrors(result.Outcome switch
        {
            ContentTransitionOutcome.Forbidden => 403,
            ContentTransitionOutcome.Conflict => 409,
            ContentTransitionOutcome.RuleFailed => 422,
            _ => 400,
        });
    }
}
