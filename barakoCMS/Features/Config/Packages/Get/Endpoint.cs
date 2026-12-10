using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Config.Packages.Get;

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
        if (row is null)
        {
            await Send.OkAsync(new InstalledPackageResponse(), ct);
            return;
        }

        // Asked and not loaded: the file can be 2 MiB. A file whose digest is not the record's hash is not this install's.
        var hasBaseline = await session.Query<TenantPackageFile>()
            .AnyAsync(f => f.Id == TenantPackageFile.SingletonId && f.Sha256 == row.Hash, ct);
        await Send.OkAsync(new InstalledPackageResponse { Installed = InstalledPackage.From(row, hasBaseline) }, ct);
    }
}
