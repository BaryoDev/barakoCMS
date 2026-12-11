using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// POST /api/config/test: runs the stored test cases of the caller's tenant, with a candidate document laid over its
/// configuration, in a scratch tenant. Nothing is sent and nothing of the real tenant changes.
/// </summary>
/// <remarks>
/// <para>
/// 404 when <c>Config:Tests:Enabled</c> is off. 400 when the document is not one, a section fails, a case named in
/// <c>only</c> is missing, or more cases would run than a call allows. 403 when the caller lacks run_workflows or the
/// capability a section of the document asks for. 409 when a test run for the tenant, or as many as the deployment
/// allows, is going already. 503 when this server cannot promise the run is captured and cleaned. A case that fails is a
/// 200 with the failure in the answer.
/// </para>
/// <para>
/// The caller is ManageConfig at the gate. In the handler it also needs run_workflows, since the cases run the tenant's
/// workflows, and each section of the document asks for the capability a plan of it asks for.
/// </para>
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal sealed class Endpoint(
    ConfigEngine engine,
    ConfigTestRunner runner,
    ConfigTestRouteOptions options,
    ICallerCapabilities capabilities,
    TenantContext tenant,
    IDocumentSession session,
    ILogger<Endpoint> logger) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/config/test");
        Definition.RequireCapability(SystemCapabilities.ManageConfig, CapabilityGate.AdminLegacyRoles);
        Claims("UserId");
        Options(x => x.RequireRateLimiting(RateLimitSetup.ConfigTestPolicy));
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (System.Text.Encoding.UTF8.GetByteCount(req.Document.GetRawText()) > ConfigTestRouteOptions.MaxDocumentBytes)
        {
            await Refuse(400, $"The document is larger than {ConfigTestRouteOptions.MaxDocumentBytes / (1024 * 1024)} MiB.", ct);
            return;
        }

        var parsed = engine.Parse(req.Document);
        if (parsed.Errors.Count > 0)
        {
            await Send.ResponseAsync(new Response { Errors = [.. parsed.Errors] }, 400, ct);
            return;
        }

        var caller = ConfigCaller.ForUser(User);
        var refusals = await engine.PlanRefusalsAsync(parsed, caller, ct);
        if (!await capabilities.HoldsAsync(User, SystemCapabilities.RunWorkflows, ct))
        {
            refusals.Insert(0, "Running a test needs the run_workflows capability, since its cases run the tenant's workflows.");
        }

        if (refusals.Count > 0)
        {
            await Send.ResponseAsync(new Response { Refusals = refusals }, 403, ct);
            return;
        }

        await RunAsync(req, parsed, caller, ct);
    }

    private async Task RunAsync(Request req, ParsedConfig parsed, ConfigCaller caller, CancellationToken ct)
    {
        var real = await engine.ReadAsync(caller, null, ct);
        var (overlay, notes) = ConfigTestOverlay.Build(real, parsed, engine.Providers);
        _ = Guid.TryParse(User.FindFirst("UserId")?.Value, out var userId);

        var outcome = await runner.RunAsync(tenant.Slug, userId, overlay, req.Only, ct);
        if (outcome.Admission != Infrastructure.Multitenancy.ScratchAdmission.Admitted)
        {
            await RefuseAdmission(outcome, ct);
            return;
        }

        var response = outcome.Response ?? new Response { Errors = [.. outcome.Errors] };
        response.Notes.InsertRange(0, notes);
        await RecordAsync(response, userId, ct);
        await Send.ResponseAsync(response, outcome.Response is null ? 400 : 200, ct);
    }

    private async Task RefuseAdmission(ConfigTestOutcome outcome, CancellationToken ct)
    {
        switch (outcome.Admission)
        {
            case Infrastructure.Multitenancy.ScratchAdmission.TenantBusy:
                await Refuse(409, "A test run for this tenant is going already. Try again when it ends.", ct);
                break;
            case Infrastructure.Multitenancy.ScratchAdmission.DeploymentBusy:
                await Refuse(409, "This server is running as many tests as it allows. Try again shortly.", ct);
                break;
            default:
                logger.LogWarning("A configuration test was not run: {Reason}", outcome.Reason);
                await Refuse(503, "This server cannot run tests, because it cannot promise that nothing a test sends leaves it, or that a test's data is removed. The server log says why.", ct);
                break;
        }
    }

    private Task Refuse(int status, string message, CancellationToken ct) =>
        Send.ResponseAsync(new Response { Errors = [message] }, status, ct);

    /// <summary>The one audit entry of a test: who ran it and how many cases, and nothing a case said.</summary>
    private async Task RecordAsync(Response response, Guid userId, CancellationToken ct)
    {
        await AuditLog.RecordAsync(session, tenant.Slug, "config.tested", userId == Guid.Empty ? null : userId, User.FindFirst("Username")?.Value,
            metadata: new Dictionary<string, object>
            {
                ["cases"] = response.Cases.Count,
                ["ran"] = response.Ran,
                ["failed"] = response.Failed,
                ["notRun"] = response.NotRun,
                ["passed"] = response.Passed,
            }, ct: ct);
        await session.SaveChangesAsync(ct);
    }
}
