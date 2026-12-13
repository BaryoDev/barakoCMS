using System.Runtime.ExceptionServices;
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
internal sealed class Endpoint(
    ConfigEngine engine,
    ConfigTestRunner runner,
    ConfigTestRouteOptions options,
    ICallerCapabilities capabilities,
    TenantContext tenant,
    IDocumentSession session,
    ILogger<Endpoint> logger) : Endpoint<Request, Response>
{
    /// <summary>How long the audit entry of a run may take to write once the run has ended.</summary>
    private static readonly TimeSpan AuditBudget = TimeSpan.FromSeconds(10);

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

        // Judged on the keys of the cases alone, so a call that is refused for them makes no scratch tenant and takes no place.
        ConfigTestChoice.Choose(ConfigTestChoice.KeysIn(overlay), req.Only, options, out var refused, out var omitted);
        if (refused.Count > 0)
        {
            await Send.ResponseAsync(new Response { Errors = refused, ErrorsOmitted = omitted, Notes = notes }, 400, ct);
            return;
        }

        var queries = await QueriesAsync(overlay, req.Only, notes, ct);
        if (queries is null)
        {
            return;
        }

        _ = Guid.TryParse(User.FindFirst("UserId")?.Value, out var userId);
        var outcome = await runner.RunAsync(tenant.Slug, userId, overlay, req.Only, ct, queries);
        if (outcome.Admission != Infrastructure.Multitenancy.ScratchAdmission.Admitted)
        {
            await RefuseAdmission(outcome, ct);
            return;
        }

        if (outcome.Fault is { } fault)
        {
            // The run happened, so its entry is written, and the exception goes where a plan's or an apply's would: to the
            // host's handler, which logs it in full and answers 500. An entry that cannot be written does not take its place.
            try
            {
                await RecordAsync(new Response(), userId, faulted: true);
            }
            catch (Exception auditFault)
            {
                logger.LogError("The audit entry of a configuration test that faulted was not written: {ExceptionType}", auditFault.GetType().Name);
            }

            ExceptionDispatchInfo.Capture(fault).Throw();
        }

        var response = outcome.Response ?? new Response { Errors = [.. outcome.Errors], ErrorsOmitted = outcome.ErrorsOmitted };
        response.Notes.InsertRange(0, notes);
        await RecordAsync(response, userId);
        await Send.ResponseAsync(response, outcome.Response is null ? 400 : 200, ct);
    }

    /// <summary>
    /// The saved queries of the caller's tenant that the cases expect the rows of, to be copied into the scratch tenant. Null
    /// when the call is answered here: 403 for a caller who may not manage queries, 400 for more queries than a call copies.
    /// </summary>
    private async Task<List<QueryDefinition>?> QueriesAsync(System.Text.Json.JsonElement overlay, List<string>? only, List<string> notes, CancellationToken ct)
    {
        var slugs = ConfigTestQueries.NamedBy(overlay, only, options);
        if (slugs.Count == 0)
        {
            return [];
        }

        if (!await capabilities.HoldsAsync(User, SystemCapabilities.ManageQueries, ct))
        {
            await Send.ResponseAsync(new Response
            {
                Refusals = ["A case that expects the rows of a saved query needs the manage_queries capability, since the saved queries of the tenant are copied into the test."],
                Notes = notes,
            }, 403, ct);
            return null;
        }

        if (slugs.Count > ConfigTestQueries.MaxCopied)
        {
            await Send.ResponseAsync(new Response
            {
                Errors = [$"The cases expect the rows of {slugs.Count} saved queries, and a call copies at most {ConfigTestQueries.MaxCopied}. Name fewer cases in only."],
                Notes = notes,
            }, 400, ct);
            return null;
        }

        return await ConfigTestQueries.ReadAsync(session, slugs, ct);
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
            case Infrastructure.Multitenancy.ScratchAdmission.LedgerFull:
                await Refuse(409, "Earlier test runs on this server are not cleaned up yet, and no new run starts until they are. An operator has to look at them. The server log says how many.", ct);
                break;
            default:
                logger.LogWarning("A configuration test was not run: {Reason}", outcome.Reason);
                await Refuse(503, "This server cannot run tests, because it cannot promise that nothing a test sends leaves it, or that a test's data is removed. The server log says why.", ct);
                break;
        }
    }

    private Task Refuse(int status, string message, CancellationToken ct) =>
        Send.ResponseAsync(new Response { Errors = [message] }, status, ct);

    /// <summary>
    /// The one audit entry of a test: who ran it and how many cases, and nothing a case said. Written under a token of its
    /// own, with a short bound, so a client that went away while the run was going does not lose the entry of a run that happened.
    /// </summary>
    private async Task RecordAsync(Response response, Guid userId, bool faulted = false)
    {
        using var budget = new CancellationTokenSource(AuditBudget);
        var counts = new Dictionary<string, object>
        {
            ["cases"] = response.Cases.Count,
            ["ran"] = response.Ran,
            ["failed"] = response.Failed,
            ["notRun"] = response.NotRun,
            ["passed"] = response.Passed,
        };
        if (faulted)
        {
            counts["faulted"] = true;
        }

        await AuditLog.RecordAsync(session, tenant.Slug, "config.tested", userId == Guid.Empty ? null : userId, User.FindFirst("Username")?.Value,
            metadata: counts, ct: budget.Token);
        await session.SaveChangesAsync(budget.Token);
    }
}
