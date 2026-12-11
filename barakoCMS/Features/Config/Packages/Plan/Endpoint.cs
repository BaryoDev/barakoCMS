using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;

namespace barakoCMS.Features.Config.Packages.Plan;

/// <summary>
/// POST /api/config/packages/plan: what installing a solution package would change, refuse or need.
/// Writes nothing.
/// </summary>
/// <remarks>
/// Gated as <c>POST /api/config/plan</c> is, and answers with the same plan, under <c>plan</c>, next
/// to the file's name, version and <c>hash</c>. The hash is what <c>install</c> takes as
/// <c>expectHash</c>.
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal sealed class Endpoint(PackageInstaller installer) : Endpoint<Request, PackageRunResponse>
{
    public override void Configure()
    {
        Post("/api/config/packages/plan");
        Definition.RequireCapability(SystemCapabilities.ManageConfig, CapabilityGate.AdminLegacyRoles);
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var result = await installer.PlanAsync(req.Document, req.From, ConfigCaller.ForUser(User), ct, req.Resolutions);
        await Send.ResponseAsync(result.Body, result.StatusCode, ct);
    }
}
