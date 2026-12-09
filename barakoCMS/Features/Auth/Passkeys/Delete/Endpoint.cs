using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.Passkeys.Delete;

internal class Request
{
    public Guid Id { get; set; }
}

/// <summary>
/// DELETE /api/auth/passkeys/{id}: remove one of the signed-in user's own passkeys. Another user's
/// passkey, and one in another tenant, answers 404 like one that does not exist.
/// </summary>
internal class Endpoint(
    IDocumentSession session,
    TenantContext tenant,
    IConfiguration config,
    barakoCMS.Core.Interfaces.IEmailService email,
    ILogger<Endpoint> logger) : Endpoint<Request>
{
    public override void Configure()
    {
        Delete("/api/auth/passkeys/{id}");
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenant.Slug);
        var user = await PasskeyCaller.LoadAsync(session, User, slug, ct);
        if (user is null)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var row = await session.LoadAsync<PasskeyCredential>(req.Id, ct);
        if (row is null || row.UserId != user.Id || !string.Equals(row.TenantSlug, slug, StringComparison.Ordinal))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        session.Delete(row);
        await AuditLog.RecordAsync(session, slug, "auth.passkey.deleted", user.Id, user.Username,
            targetType: nameof(PasskeyCredential), targetId: row.Id.ToString(),
            ipAddress: barakoCMS.Infrastructure.DeviceContext.From(HttpContext).IpAddress, ct: ct);
        await session.SaveChangesAsync(ct);

        await PasskeyNotice.SendAsync(email, config, logger, user, added: false, row.Name, ct);
        await Send.NoContentAsync(ct);
    }
}
