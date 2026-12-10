using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Config.Packages.Remove;

/// <summary>
/// DELETE /api/config/packages: forgets which solution package the caller's tenant runs. The
/// configuration the package applied stays exactly as it is.
/// </summary>
/// <remarks>
/// Answers 204 whether or not a package was recorded, so a repeat is harmless. The way out of a wrong
/// install, since a tenant runs one package and a second install is refused.
/// </remarks>
internal sealed class Endpoint(IDocumentSession session, TenantContext tenant) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Delete("/api/config/packages");
        Definition.RequireCapability(SystemCapabilities.ManageConfig, CapabilityGate.AdminLegacyRoles);
        Claims("UserId");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var row = await session.LoadAsync<TenantPackage>(TenantPackage.SingletonId, ct);
        if (row is not null)
        {
            session.Delete(row);
            Guid? actorId = Guid.TryParse(User.FindFirst("UserId")?.Value, out var id) ? id : null;
            await AuditLog.RecordAsync(session, tenant.Slug, "package.removed", actorId, User.FindFirst("Username")?.Value,
                targetType: nameof(TenantPackage), targetId: TenantPackage.SingletonId.ToString(),
                metadata: new() { ["name"] = row.Name, ["version"] = row.Version, ["hash"] = row.Hash }, ct: ct);
            await session.SaveChangesAsync(ct);
        }

        await Send.NoContentAsync(ct);
    }
}
