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
/// or a destructive change, and nothing is written in each. A first install never allows a destructive change.
/// </para>
/// <para>
/// 409 as well when <c>expectHash</c> is not the hash of this file, and when the tenant already runs
/// another package, or another version of this one and the request has no <c>upgrade</c>. The same file
/// again answers 200 with <c>state: same</c> and writes nothing.
/// </para>
/// <para>
/// A request that sends <c>upgrade</c> for another version of the installed package is an upgrade. It
/// carries <c>expectPlan</c>, the token of a plan of this file, and may allow the destructive changes of that
/// plan. It answers 409 for a downgrade, for an item that needs a decision and has none, for destructive
/// changes it does not allow, and for a plan that is not the one <c>expectPlan</c> names.
/// </para>
/// <para>
/// <c>requireTests</c> holds an install, a first one or an upgrade, to the test cases as it does an apply: they run first
/// with the file laid over the tenant's configuration, and one that fails or does not run answers 409 with the cases in
/// <c>plan.tests</c> and writes nothing. A plan does not run them. See <c>POST /api/config/apply</c>.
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
        var result = await installer.InstallAsync(req.Document, req.ExpectHash!, ConfigCaller.ForUser(User), ct, req.Upgrade, req.RequireTests);
        await Send.ResponseAsync(result.Body, result.StatusCode, ct);
    }
}
