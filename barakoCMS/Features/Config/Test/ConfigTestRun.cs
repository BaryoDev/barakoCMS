using System.Runtime.ExceptionServices;
using System.Security.Claims;
using System.Threading.RateLimiting;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Config.Test;

/// <summary>What a configuration test answered, and the status it is answered with.</summary>
internal sealed record ConfigTestAnswer(int Status, Response Response);

/// <summary>
/// Runs the test cases of the caller's tenant with a candidate document laid over its configuration, and answers as
/// <c>POST /api/config/test</c> does. The route and an apply that requires its cases both call it, so a run made for an
/// apply is held to the same capabilities, bounds, admission and audit entry as the route.
/// </summary>
/// <remarks>
/// A fault of the server (an exception while the configuration is applied or a case is set up) is rethrown after the
/// audit entry of the run is written, so it is answered as on a plan or an apply.
/// </remarks>
internal sealed class ConfigTestRun(
    ConfigEngine engine,
    ConfigTestRunner runner,
    ConfigTestRouteOptions options,
    ICallerCapabilities capabilities,
    ConfigTestQuota quota,
    IHttpContextAccessor http,
    TenantContext tenant,
    IDocumentSession session,
    ILogger<ConfigTestRun> logger)
{
    /// <summary>How long the audit entry of a run may take to write once the run has ended.</summary>
    private static readonly TimeSpan AuditBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Runs the cases for <paramref name="caller"/>, who is signed in. 403 when the caller lacks run_workflows or the
    /// capability a section asks for, 400 when the cases or the document are refused, 409 or 503 when no run is admitted,
    /// and 200 otherwise, whether the cases passed or not.
    /// </summary>
    /// <remarks>
    /// <paramref name="forApply"/> is for an apply or an install that requires the cases. It has no <c>only</c>, so a tenant
    /// with more cases than a call runs is told how to raise the bound. It runs nothing and takes no place when there is no case
    /// to run, and it counts one call in the user's configuration test bucket, which the route is counted in already.
    /// </remarks>
    public async Task<ConfigTestAnswer> RunAsync(
        ParsedConfig parsed, ConfigCaller caller, IReadOnlyList<string>? only, CancellationToken ct, bool forApply = false, int documentBytes = 0)
    {
        var user = caller.Principal ?? throw new ArgumentException("A test runs for a signed-in caller.", nameof(caller));
        var refusals = await engine.PlanRefusalsAsync(parsed, caller, ct);
        if (!await capabilities.HoldsAsync(user, SystemCapabilities.RunWorkflows, ct))
        {
            refusals.Insert(0, "Running a test needs the run_workflows capability, since its cases run the tenant's workflows.");
        }

        if (refusals.Count > 0)
        {
            return new ConfigTestAnswer(403, new Response { Refusals = refusals });
        }

        var real = await engine.ReadAsync(caller, null, ct);
        var (overlay, notes) = ConfigTestOverlay.Build(real, parsed, engine.Providers);

        // Judged on the keys of the cases alone, so a call that is refused for them makes no scratch tenant and takes no place.
        var keys = ConfigTestChoice.KeysIn(overlay);
        ConfigTestChoice.Choose(
            keys, only, options, out var refused, out var omitted, forApply ? ConfigTestChoice.RaiseAdvice : ConfigTestChoice.NameSomeAdvice);
        if (refused.Count > 0)
        {
            return new ConfigTestAnswer(400, new Response { Errors = refused, ErrorsOmitted = omitted, Notes = notes });
        }

        if (forApply && keys.Count == 0)
        {
            return new ConfigTestAnswer(200, new Response { Passed = true, Notes = [.. notes, NoCases] });
        }

        // The route refuses a document over the bound before it parses it. An apply has no such bound of its own, so it is held to it
        // here, and only when there are cases to run.
        if (forApply && documentBytes > ConfigTestRouteOptions.MaxDocumentBytes)
        {
            return Refuse(409, $"The document is larger than {ConfigTestRouteOptions.MaxDocumentBytes / (1024 * 1024)} MiB, which is the most a test run takes. Send requireTests as false to go on without the cases.");
        }

        var queries = await QueriesAsync(user, overlay, only, notes, ct);
        if (queries.Answer is not null)
        {
            return queries.Answer;
        }

        if (forApply && await QuotaRefusalAsync(user, ct) is { } used)
        {
            return used;
        }

        _ = Guid.TryParse(user.FindFirst("UserId")?.Value, out var userId);
        var outcome = await runner.RunAsync(tenant.Slug, userId, overlay, only, ct, queries.Found);
        return outcome.Admission != ScratchAdmission.Admitted
            ? RefuseAdmission(outcome)
            : await FinishAsync(user, userId, outcome, notes);
    }

    /// <summary>What the runner says when there is nothing to run.</summary>
    internal const string NoCases = "There are no test cases to run.";

    /// <summary>429 when the user has used the calls a minute allows for running cases, and null otherwise.</summary>
    private async Task<ConfigTestAnswer?> QuotaRefusalAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        using var lease = await quota.AcquireAsync(user, ct);
        if (lease.IsAcquired)
        {
            return null;
        }

        // The header is set as the route's 429 sets it, a fixed window's whole length, and the answer goes out with it.
        var wait = " Try again shortly.";
        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var after))
        {
            var seconds = (long)Math.Ceiling(after.TotalSeconds);
            wait = $" Try again in {seconds} seconds.";
            if (http.HttpContext is { } context)
            {
                context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return Refuse(429, "Too many calls have run test cases in the last minute." + wait);
    }

    private async Task<ConfigTestAnswer> FinishAsync(ClaimsPrincipal user, Guid userId, ConfigTestOutcome outcome, List<string> notes)
    {
        if (outcome.Fault is { } fault)
        {
            // The run happened, so its entry is written, and the exception goes where a plan's or an apply's would: to the
            // host's handler, which logs it in full and answers 500. An entry that cannot be written does not take its place.
            try
            {
                await RecordAsync(user, new Response(), userId, faulted: true);
            }
            catch (Exception auditFault)
            {
                logger.LogError("The audit entry of a configuration test that faulted was not written: {ExceptionType}", auditFault.GetType().Name);
            }

            ExceptionDispatchInfo.Capture(fault).Throw();
        }

        var response = outcome.Response ?? new Response { Errors = [.. outcome.Errors], ErrorsOmitted = outcome.ErrorsOmitted };
        response.Notes.InsertRange(0, notes);
        await RecordAsync(user, response, userId);
        return new ConfigTestAnswer(outcome.Response is null ? 400 : 200, response);
    }

    /// <summary>The saved queries the run copies, or the answer when the call is refused for them.</summary>
    private sealed record Queries(List<QueryDefinition> Found, ConfigTestAnswer? Answer);

    /// <summary>
    /// The saved queries of the caller's tenant that the cases expect the rows of, to be copied into the scratch tenant.
    /// 403 for a caller who may not manage queries, 400 for more queries than a call copies.
    /// </summary>
    private async Task<Queries> QueriesAsync(
        ClaimsPrincipal user, JsonElement overlay, IReadOnlyList<string>? only, List<string> notes, CancellationToken ct)
    {
        var slugs = ConfigTestQueries.NamedBy(overlay, only, options);
        if (slugs.Count == 0)
        {
            return new Queries([], null);
        }

        if (!await capabilities.HoldsAsync(user, SystemCapabilities.ManageQueries, ct))
        {
            return new Queries([], new ConfigTestAnswer(403, new Response
            {
                Refusals = ["A case that expects the rows of a saved query needs the manage_queries capability, since the saved queries of the tenant are copied into the test."],
                Notes = notes,
            }));
        }

        if (slugs.Count > ConfigTestQueries.MaxCopied)
        {
            return new Queries([], new ConfigTestAnswer(400, new Response
            {
                Errors = [$"The cases expect the rows of {slugs.Count} saved queries, and a call copies at most {ConfigTestQueries.MaxCopied}. Name fewer cases in only."],
                Notes = notes,
            }));
        }

        return new Queries(await ConfigTestQueries.ReadAsync(session, slugs, ct), null);
    }

    private ConfigTestAnswer RefuseAdmission(ConfigTestOutcome outcome)
    {
        switch (outcome.Admission)
        {
            case ScratchAdmission.TenantBusy:
                return Refuse(409, "A test run for this tenant is going already. Try again when it ends.");
            case ScratchAdmission.DeploymentBusy:
                return Refuse(409, "This server is running as many tests as it allows. Try again shortly.");
            case ScratchAdmission.LedgerFull:
                return Refuse(409, "Earlier test runs on this server are not cleaned up yet, and no new run starts until they are. An operator has to look at them. The server log says how many.");
            default:
                logger.LogWarning("A configuration test was not run: {Reason}", outcome.Reason);
                return Refuse(503, "This server cannot run tests, because it cannot promise that nothing a test sends leaves it, or that a test's data is removed. The server log says why.");
        }
    }

    internal static ConfigTestAnswer Refuse(int status, string message) =>
        new(status, new Response { Errors = [message] });

    /// <summary>
    /// The one audit entry of a test: who ran it and how many cases, and nothing a case said. Written under a token of its
    /// own, with a short bound, so a client that went away while the run was going does not lose the entry of a run that happened.
    /// </summary>
    private async Task RecordAsync(ClaimsPrincipal user, Response response, Guid userId, bool faulted = false)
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

        await AuditLog.RecordAsync(session, tenant.Slug, "config.tested", userId == Guid.Empty ? null : userId, user.FindFirst("Username")?.Value,
            metadata: counts, ct: budget.Token);
        await session.SaveChangesAsync(budget.Token);
    }
}
