using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Config.Packages.List;

/// <summary>
/// GET /api/config/packages: the solution package the caller's tenant runs, or <c>installed: null</c>
/// for a tenant with none, such as one configured by hand.
/// </summary>
/// <remarks>
/// A single object and not a page, since a tenant runs one package. Gated as
/// <c>GET /api/config/export</c> is.
/// </remarks>
internal sealed class Endpoint(IQuerySession session) : EndpointWithoutRequest<InstalledPackageResponse>
{
    public override void Configure()
    {
        Get("/api/config/packages");
        Definition.RequireCapability(SystemCapabilities.ManageConfig, CapabilityGate.AdminLegacyRoles);
        Claims("UserId");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var row = await session.LoadAsync<TenantPackage>(TenantPackage.SingletonId, ct);
        await Send.OkAsync(new InstalledPackageResponse { Installed = row is null ? null : InstalledPackage.From(row) }, ct);
    }
}
