using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;

namespace barakoCMS.Features.Screens.List;

/// <summary>
/// GET /api/screens. The screens the caller's own roles are listed on, in the shape module screens
/// have, so one console renderer draws both. A hidden screen is not in the list.
/// </summary>
/// <remarks>
/// Any signed-in caller. A screen is not access control: it says what to draw, and each action on it
/// still goes through its own endpoint's checks. Sorted by order then slug, and <c>order</c> is
/// renumbered 0 to n-1 among the screens this caller sees. <c>?all=true</c> is the manager's view.
/// </remarks>
internal sealed class Endpoint(ScreenReader reader) : Endpoint<Request, PaginatedResponse<ScreenResponse>>
{
    public override void Configure()
    {
        Get("/api/screens");
        Definition.ChecksCapability(SystemCapabilities.ManageScreens);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var everything = await reader.AllAsync(ct);
        var viewer = ScreenViewer.Admin;
        var shown = everything;

        if (req.All)
        {
            if (!await CapabilityGateProcessor.HoldsAsync(HttpContext, ScreenGates.Manage, ct))
            {
                ThrowError("Listing every screen needs the 'manage_screens' capability.", 403);
                return;
            }
        }
        else
        {
            var held = await reader.CallerRoleIdsAsync(User, ct);
            shown = everything.Where(s => ScreenReader.IsFor(s, held)).ToList();
            viewer = new ScreenViewer(User, await CapabilityGateProcessor.HoldsAsync(HttpContext, ScreenGates.Run, ct));
        }

        var page = shown.Skip(req.Skip).Take(req.Take).ToList();
        var rendered = await reader.RenderAsync(page, viewer, ct);

        await Send.OkAsync(new PaginatedResponse<ScreenResponse>
        {
            Items = rendered.Select((s, i) => s with { Order = req.Skip + i }).ToList(),
            Page = req.Page,
            PageSize = req.PageSize,
            TotalItems = shown.Count,
        }, ct);
    }
}
