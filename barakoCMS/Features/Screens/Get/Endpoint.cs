using barakoCMS.Infrastructure.Auth;
using FastEndpoints;

namespace barakoCMS.Features.Screens.Get;

/// <summary>
/// GET /api/screens/{slug}. One screen, when the caller's own roles are listed on it. A screen the
/// caller may not see answers 404, the same as a slug that is not there.
/// </summary>
internal sealed class Endpoint(ScreenReader reader) : EndpointWithoutRequest<ScreenResponse>
{
    public override void Configure()
    {
        Get("/api/screens/{slug}");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;
        var held = await reader.CallerRoleIdsAsync(User, ct);
        var seen = (await reader.AllAsync(ct)).Where(s => ScreenReader.IsFor(s, held)).ToList();

        var position = seen.FindIndex(s => string.Equals(s.Slug, slug, StringComparison.Ordinal));
        if (position < 0)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var viewer = new ScreenViewer(User, await CapabilityGateProcessor.HoldsAsync(HttpContext, ScreenGates.Run, ct));
        var shown = (await reader.RenderAsync([seen[position]], viewer, ct))[0];
        await Send.OkAsync(shown with { Order = position }, ct);
    }
}
