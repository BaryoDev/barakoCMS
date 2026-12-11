using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Users.ListPasskeys;

internal class Request : PaginatedRequest
{
    /// <summary>Bound from the {userId} route segment.</summary>
    public Guid UserId { get; set; }
}

internal class Response
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Tenant { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public List<string> Transports { get; set; } = [];
}

/// <summary>
/// GET /api/users/{userId}/passkeys: an administrator holding manage_users lists another user's passkeys
/// in every tenant, newest first, so they can tell which to remove for someone who lost a device. The
/// checks are those of <c>POST /api/users/{userId}/mfa/reset</c>. Never the credential id or the key.
/// </summary>
internal class Endpoint(
    IQuerySession session,
    TenantContext tenant,
    IConfiguration configuration) : Endpoint<Request, PaginatedResponse<Response>>
{
    public override void Configure()
    {
        Get("/api/users/{userId}/passkeys");
        Definition.RequireCapability(SystemCapabilities.ManageUsers, "SuperAdmin");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var verdict = await AdminPasskeyGuard.CheckAsync(session, tenant, configuration, User, req.UserId, refuseSelf: false, ct);
        if (!verdict.Allowed)
        {
            await verdict.SendAsync(HttpContext, ct);
            return;
        }

        var page = await session.Query<PasskeyCredential>()
            .Where(c => c.UserId == req.UserId)
            .OrderByDescending(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToPagedResponseAsync(req, ct);

        await Send.ResponseAsync(page.Map(c => new Response
        {
            Id = c.Id,
            Name = c.Name,
            Tenant = c.TenantSlug,
            CreatedAt = c.CreatedAt,
            LastUsedAt = c.LastUsedAt,
            Transports = c.Transports,
        }), cancellation: ct);
    }
}
