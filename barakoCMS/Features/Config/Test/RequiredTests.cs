using System.Text;
using System.Text.Json;
using barakoCMS.Core.Interfaces;

namespace barakoCMS.Features.Config.Test;

/// <summary>What the check of the required cases decided: the refusal that ends the call, or the cases that passed.</summary>
/// <param name="Refused">The answer that ends the call. Null when the call goes on, with or without cases.</param>
/// <param name="Tests">The cases that ran and passed, to be attached to the answer of the call that follows.</param>
internal sealed record RequiredTestsOutcome(ConfigRunResult? Refused, Response? Tests);

/// <summary>
/// Makes an apply or a package install run the test cases first, and refuses it, with nothing written, when one fails
/// or does not run.
/// </summary>
/// <remarks>
/// <para>
/// The call asks for it with <c>requireTests</c>, and a call that does not say gets <c>Config:Tests:RequireOnApply</c>,
/// which is off. A call that sends <c>requireTests: false</c> is never held to the cases, whatever the setting says.
/// </para>
/// <para>
/// The document is planned first. A document the apply would refuse anyway (errors, refusals, conflicts, a destructive
/// change that is not allowed) runs no cases, and the apply that follows answers as it always has. Otherwise the cases run
/// through <see cref="ConfigTestRun"/>, so the capabilities, the bounds, the admission of a scratch tenant and the audit
/// entry are the route's. No cases at all is a pass, so turning the setting on does not block a tenant that has none yet.
/// </para>
/// <para>
/// The cases run against the tenant as it is when they start, and the apply that follows writes under its own
/// transaction and conflict checks. A change made in between is not compared.
/// </para>
/// </remarks>
internal sealed class RequiredTests(ConfigTestRouteOptions options, ConfigEngine engine, ConfigTestRun run)
{
    /// <summary>Whether a call that sent <paramref name="requested"/> is held to the cases.</summary>
    public bool IsRequired(bool? requested) => requested ?? options.RequireOnApply;

    /// <param name="context">What the audit entry of a refusal says besides why, such as the package it is for.</param>
    public async Task<RequiredTestsOutcome> CheckAsync(
        JsonElement document, ConfigCaller caller, bool allowDestructive, CancellationToken ct,
        IReadOnlyDictionary<string, object>? context = null)
    {
        var plan = await engine.RunAsync(document, caller, apply: false, allowDestructive, ct);
        if (Blocked(plan, allowDestructive) || (await engine.ApplyRefusalsAsync(engine.Parse(document), caller, ct)).Count > 0)
        {
            return new RequiredTestsOutcome(null, null);
        }

        if (Encoding.UTF8.GetByteCount(document.GetRawText()) > ConfigTestRouteOptions.MaxDocumentBytes)
        {
            return await RefusedAsync(caller, 409, Errors(plan.Response,
                $"The document is larger than {ConfigTestRouteOptions.MaxDocumentBytes / (1024 * 1024)} MiB, which is the most a test run takes, so the test cases were not run and nothing was applied. Send requireTests as false to go on without them."),
                "not-run", context, ct);
        }

        if (!options.Enabled)
        {
            return await RefusedAsync(caller, 409, Errors(plan.Response,
                "The test cases are required for this call, and running them is turned off on this server (Config:Tests:Enabled). Nothing was applied. Send requireTests as false to go on without them."),
                "off", context, ct);
        }

        var answer = await run.RunAsync(engine.Parse(document), caller, null, ct, forApply: true);
        return answer.Status == 200 && answer.Response.Passed
            ? new RequiredTestsOutcome(null, answer.Response)
            : await RefusedAsync(caller, StatusOf(answer), Refusal(answer, plan.Response), Kind(answer), context, ct);
    }

    /// <summary>A plan the apply would answer with anything but 200, which the apply then answers for itself.</summary>
    private static bool Blocked(ConfigRunResult plan, bool allowDestructive) =>
        ConfigEngine.StatusFor(plan.Response, apply: true, allowDestructive) != 200;

    /// <summary>A run that made no answer about the cases (403, 400, 409, 503) keeps its status, and a 400 is a conflict here.</summary>
    private static int StatusOf(ConfigTestAnswer answer) => answer.Status switch
    {
        200 => 409,
        400 => 409,
        var status => status,
    };

    private static string Kind(ConfigTestAnswer answer) => answer.Status == 200 ? "failed" : "not-run";

    private static ConfigPlanResponse Refusal(ConfigTestAnswer answer, ConfigPlanResponse plan)
    {
        var tests = answer.Response;
        if (answer.Status == 403)
        {
            return new ConfigPlanResponse { Refusals = [.. tests.Refusals], Sections = plan.Sections };
        }

        var message = answer.Status == 200
            ? $"{tests.Failed} of the test cases failed and {tests.NotRun} did not run, so nothing was applied."
            : "The test cases could not run, so nothing was applied.";
        return new ConfigPlanResponse
        {
            Errors = [message, .. tests.Errors],
            Sections = plan.Sections,
            Tests = answer.Status == 200 ? tests : null,
        };
    }

    private static ConfigPlanResponse Errors(ConfigPlanResponse plan, string message) =>
        new() { Errors = [message], Sections = plan.Sections };

    private async Task<RequiredTestsOutcome> RefusedAsync(
        ConfigCaller caller, int status, ConfigPlanResponse response, string kind, IReadOnlyDictionary<string, object>? context, CancellationToken ct)
    {
        var refused = new ConfigRunResult(status, response);
        var metadata = new Dictionary<string, object>(context ?? new Dictionary<string, object>()) { ["requireTests"] = kind };
        await engine.RecordRefusalAsync(caller, refused, metadata, ct);
        return new RequiredTestsOutcome(refused, null);
    }
}
