using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Screens.Delete;

/// <summary>
/// DELETE /api/screens/{slug}. Removes a stored screen for good. A screen holds no secret and is
/// cheap to store again, so there is no soft delete.
/// </summary>
internal sealed class Endpoint(IDocumentSession session, TenantContext tenant) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Delete("/api/screens/{slug}");
        Definition.RequireCapability(SystemCapabilities.ManageScreens, "SuperAdmin", "Admin");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;
        if (!ScreenShape.IsSlug(slug))
        {
            ThrowError(ScreenShape.SlugMessage, 400);
            return;
        }

        await ScreenSave.LockAsync(session, ct);

        var screen = await session.Query<ScreenDefinition>().FirstOrDefaultAsync(s => s.Slug == slug, ct);
        if (screen is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        session.Delete(screen);
        await ScreenSave.RecordAsync(session, tenant.Slug, "screen.deleted", screen, User, ct);
        await session.SaveChangesAsync(ct);
        await Send.NoContentAsync(ct);
    }
}
