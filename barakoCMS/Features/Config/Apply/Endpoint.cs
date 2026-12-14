using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.Test;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;

namespace barakoCMS.Features.Config.Apply;

/// <summary>
/// POST /api/config/apply: converges the caller's tenant to a document, all of it or none of it.
/// </summary>
/// <remarks>
/// <para>
/// Answers with the plan it ran. 400 when a section cannot be applied as written, 403 when the
/// caller may not make a change it asks for, and 409 when stored state stops a change the way its
/// own route would refuse it (a field change running on a type it changes, or a field it leaves
/// out that a block binding names), or when it holds a destructive change and
/// <c>allowDestructive</c> was not sent. In each of those nothing is written.
/// </para>
/// <para>
/// With <c>requireTests</c> true, or left out while <c>Config:Tests:RequireOnApply</c> is on, the test cases run first, as
/// <c>POST /api/config/test</c> runs them. A case that fails or does not run answers 409 with the plan and the cases in
/// <c>tests</c>, and nothing is written. A caller without run_workflows gets 403, and a server that cannot run tests answers
/// 409 or 503 as that route does. The cases that passed are in <c>tests</c> of the answer. With <c>requireTests</c> false, or
/// left out while the setting is off, no case runs and the answer has no <c>tests</c>.
/// </para>
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal sealed class Endpoint(ConfigEngine engine, RequiredTests required) : Endpoint<Request, ConfigPlanResponse>
{
    public override void Configure()
    {
        Post("/api/config/apply");
        Definition.RequireCapability(SystemCapabilities.ManageConfig, CapabilityGate.AdminLegacyRoles);
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var caller = ConfigCaller.ForUser(User);
        var gate = new RequiredTestsOutcome(null, null);
        if (required.IsRequired(req.RequireTests))
        {
            gate = await required.CheckAsync(req.Document, caller, req.AllowDestructive, ct);
            if (gate.Refused is { } refused)
            {
                await Send.ResponseAsync(refused.Response, refused.StatusCode, ct);
                return;
            }
        }

        var result = await engine.RunAsync(req.Document, caller, apply: true, req.AllowDestructive, ct);
        result.Response.Tests = gate.Tests;
        await Send.ResponseAsync(result.Response, result.StatusCode, ct);
    }
}
