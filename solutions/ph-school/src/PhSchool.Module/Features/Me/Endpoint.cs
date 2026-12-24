using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;
using Marten;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Me;

/// <summary>
/// GET /api/schools/me. What the caller may do in this school, so a screen shows only what will be answered.
/// Showing or hiding is no protection: every route still asks for itself.
/// </summary>
internal sealed class Endpoint(IQuerySession session, IPermissionResolver permissions) : EndpointWithoutRequest<Response>
{
    public override void Configure() => Get("/api/schools/me");

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId) || await session.LoadAsync<User>(userId, ct) is not { } user)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var capabilities = new List<string>();
        foreach (var capability in SchoolCapabilities.All)
        {
            if (await permissions.HasCapabilityAsync(userId, capability, ct))
            {
                capabilities.Add(capability);
            }
        }

        await Send.OkAsync(new Response(capabilities, await TypesAsync(user, "create", ct), await TypesAsync(user, "update", ct)), ct);
    }

    private async Task<IReadOnlyList<string>> TypesAsync(User user, string action, CancellationToken ct)
    {
        var may = new List<string>();
        foreach (var type in SchoolTypeDefinitions.Names)
        {
            if (await permissions.CanPerformActionAsync(user, type, action, null, ct))
            {
                may.Add(type);
            }
        }

        return may;
    }
}

/// <summary>The capabilities of this module, and the types the caller may create and update. A type is listed when it goes for some entries, such as a teacher's own classes.</summary>
internal sealed record Response(IReadOnlyList<string> Capabilities, IReadOnlyList<string> MayCreate, IReadOnlyList<string> MayUpdate);
