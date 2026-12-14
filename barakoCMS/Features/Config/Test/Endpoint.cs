using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using FastEndpoints;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// POST /api/config/test: runs the stored test cases of the caller's tenant, with a candidate document laid over its
/// configuration, in a scratch tenant. Nothing is sent and nothing of the real tenant changes.
/// </summary>
/// <remarks>
/// <para>
/// 404 when <c>Config:Tests:Enabled</c> is off, to a caller past the gate and the rate limit, before the request is bound.
/// 400 when the document is not one, a section of it or of the tenant's configuration merged with it fails to apply, a
/// case named in <c>only</c> is missing, or more cases would run than a call allows. The case checks run before a run is
/// admitted, so a refused call takes no place and makes no scratch tenant. 400 also when the cases expect the rows of more
/// than 100 saved queries. 403 when the caller lacks run_workflows or the capability a section of the document asks for, or
/// lacks manage_queries when a case expects the rows of a saved query. 409 when a test run for the tenant, or as many as the deployment
/// allows, is going already. 503 when this server cannot promise the run is captured and cleaned. An exception while the
/// configuration is applied or a case is set up is rethrown after the audit entry of the run is written, so it is
/// answered as on a plan or an apply: 500 from the host's handler, or 400 for a JsonException, which FastEndpoints answers
/// itself on every route. A case that fails is a 200 with the failure in the
/// answer, and one that needs something the test tenant lacks is reported not run.
/// </para>
/// <para>
/// The caller is ManageConfig at the gate. In the handler it also needs run_workflows, since the cases run the tenant's
/// workflows, and each section of the document asks for the capability a plan of it asks for.
/// </para>
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal sealed class Endpoint(ConfigEngine engine, ConfigTestRun run) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/config/test");
        Definition.RequireCapability(SystemCapabilities.ManageConfig, CapabilityGate.AdminLegacyRoles);
        Claims("UserId");
        Options(x =>
        {
            x.RequireRateLimiting(RateLimitSetup.ConfigTestPolicy);
            x.AddEndpointFilter(OffWhenDisabled);
        });
    }

    /// <summary>
    /// Answers 404 for a route that is off before the request is bound, so a body that is not even JSON gets the same
    /// answer as one that is.
    /// </summary>
    private static async ValueTask<object?> OffWhenDisabled(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        context.HttpContext.RequestServices.GetRequiredService<ConfigTestRouteOptions>().Enabled
            ? await next(context)
            : Microsoft.AspNetCore.Http.Results.NotFound();

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(req.Document.GetRawText()) > ConfigTestRouteOptions.MaxDocumentBytes)
        {
            await Send.ResponseAsync(
                new Response { Errors = [$"The document is larger than {ConfigTestRouteOptions.MaxDocumentBytes / (1024 * 1024)} MiB."] }, 400, ct);
            return;
        }

        var parsed = engine.Parse(req.Document);
        if (parsed.Errors.Count > 0)
        {
            await Send.ResponseAsync(new Response { Errors = [.. parsed.Errors] }, 400, ct);
            return;
        }

        var answer = await run.RunAsync(parsed, ConfigCaller.ForUser(User), req.Only, ct);
        await Send.ResponseAsync(answer.Response, answer.Status, ct);
    }
}
