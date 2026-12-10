using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;

namespace barakoCMS.Features.Config.Packages.Install;

/// <summary>
/// POST /api/config/packages/install: applies a solution package to the caller's tenant, all of it or
/// none of it, and records which package and version the tenant runs.
/// </summary>
/// <remarks>
/// <para>
/// The same gate as <c>POST /api/config/apply</c>, and the same engine: 400 when the file or a
/// section cannot be read, 403 when the caller may not make a change it asks for, 409 for a conflict
/// or a destructive change (a package never allows one), and nothing is written in each.
/// </para>
/// <para>
/// 409 as well when <c>expectHash</c> is not the hash of this file, and when the tenant already runs
/// another package or another version. The same file again answers 200 with <c>state: same</c> and
/// writes nothing.
/// </para>
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal sealed class Endpoint(PackageInstaller installer) : Endpoint<Request, PackageRunResponse>
{
    public override void Configure()
    {
        Post("/api/config/packages/install");
        Definition.RequireCapability(SystemCapabilities.ManageConfig, CapabilityGate.AdminLegacyRoles);
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var result = await installer.InstallAsync(req.Document, req.ExpectHash!, ConfigCaller.ForUser(User), ct);
        await Send.ResponseAsync(result.Body, result.StatusCode, ct);
    }
}
