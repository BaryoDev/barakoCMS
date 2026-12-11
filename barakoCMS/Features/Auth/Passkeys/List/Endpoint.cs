using barakoCMS.Features.Auth.Passkeys.RegisterFinish;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.Passkeys.List;

internal class Request : PaginatedRequest
{
}

/// <summary>GET /api/auth/passkeys: the signed-in user's own passkeys in this tenant, newest first.</summary>
internal class Endpoint(
    IQuerySession session,
    TenantContext tenant) : Endpoint<Request, PaginatedResponse<PasskeyResponse>>
{
    public override void Configure()
    {
        Get("/api/auth/passkeys");
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var slug = barakoCMS.Infrastructure.Auth.TenantSlugs.Normalise(tenant.Slug);
        var user = await PasskeyCaller.LoadAsync(session, User, slug, ct);
        if (user is null)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var page = await session.Query<PasskeyCredential>()
            .Where(c => c.UserId == user.Id && c.TenantSlug == slug)
            .OrderByDescending(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToPagedResponseAsync(req, ct);

        await Send.ResponseAsync(page.Map(PasskeyViews.Of), cancellation: ct);
    }
}
