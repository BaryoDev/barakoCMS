using System.Diagnostics;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Numbering;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Features.Config.Test;

/// <summary>How a configuration test ended: why it did not start, or the answer.</summary>
/// <param name="Admission">Whether a scratch tenant was made.</param>
/// <param name="Reason">Why a scratch tenant was not made, for the log and never for the caller.</param>
/// <param name="Response">The answer, when the run reached the cases.</param>
/// <param name="Errors">Why nothing ran, when the document or the cases are refused.</param>
/// <param name="ErrorsOmitted">Errors beyond the ones listed.</param>
/// <param name="Fault">The exception the server failed with, when the run ended in one that is not the caller's document being wrong.</param>
internal sealed record ConfigTestOutcome(
    ScratchAdmission Admission, string? Reason, Response? Response, IReadOnlyList<string> Errors, int ErrorsOmitted = 0, Exception? Fault = null);

/// <summary>
/// Runs the stored test cases of a configuration in a scratch tenant: applies the overlay, fires each case's event,
/// drains the workflows it queued, and checks what the capture kept.
/// </summary>
/// <remarks>
/// <para>
/// Everything happens inside <see cref="ScratchTenantRun"/>, so the tenant is removed however the run ends, and the
/// seams that send are the capturing ones. A case that throws is a failed case that names the exception type and
/// nothing else, so no text a case made reaches a log line. A cancelled run marks the case it was in and the ones after
/// it as not run.
/// </para>
/// <para>
/// A case acts as the system: it holds no user, and nothing here tests who may do what.
/// </para>
/// </remarks>
internal sealed class ConfigTestRunner(
    ScratchTenantRun scratch,
    IServiceProvider root,
    ConfigTestRouteOptions options,
    ILogger<ConfigTestRunner> logger)
{
    private const int MaxRunsListed = 50;

    private const int MaxListedPerKind = 20;

    private const int MaxStepsPerRun = 20;

    private const int Shown = 500;

    private const int MaxRefusals = 10;

    /// <summary>Tests only: runs in the scratch tenant just before the overlay is applied. What it throws is read as the apply would be.</summary>
    internal Func<ScratchScope, CancellationToken, Task>? BeforeOverlay { get; set; }

    /// <summary>Tests only: runs once the overlay is applied, before the first case.</summary>
    internal Func<ScratchScope, CancellationToken, Task>? AfterOverlay { get; set; }

    /// <summary>Tests only: runs with the case's key once a case has ended and what it made has been removed.</summary>
    internal Func<ScratchScope, string, CancellationToken, Task>? AfterCase { get; set; }

    /// <summary>Tests only: runs with the scratch slug once a run has ended and its tenant has been removed, however it ended.</summary>
    internal Action<string>? Ended { get; set; }

    public async Task<ConfigTestOutcome> RunAsync(
        string tenant, Guid? startedBy, JsonElement overlay, IReadOnlyList<string>? only, CancellationToken ct)
    {
        if (ScratchTenants.IsScratch(tenant) || (tenant != Tenant.DefaultSlug && !TenantHandles.IsValidHandle(tenant)))
        {
            return new ConfigTestOutcome(ScratchAdmission.Unsupported, "The tenant's slug is not one a scratch run accepts.", null, []);
        }

        string? slug = null;
        ScratchRunResult<ConfigTestOutcome> result;
        try
        {
            result = await scratch.RunAsync(tenant, startedBy, (scope, token) =>
            {
                slug = scope.Slug;
                return ExecuteAsync(scope, overlay, only, token);
            }, ct);
        }
        finally
        {
            if (slug is not null)
            {
                Ended?.Invoke(slug);
            }
        }

        if (result.Admission != ScratchAdmission.Admitted)
        {
            return new ConfigTestOutcome(result.Admission, result.Reason, null, []);
        }

        if (!result.Cleaned)
        {
            logger.LogWarning("A configuration test left its scratch tenant for the janitor to remove");
        }

        return result.Value!;
    }

    private async Task<ConfigTestOutcome> ExecuteAsync(
        ScratchScope scope, JsonElement overlay, IReadOnlyList<string>? only, CancellationToken ct)
    {
        try
        {
            return await ExecuteCasesAsync(scope, overlay, only, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The request ended or the run's time ran out before the first case. No case ran, and each says so.
            return new ConfigTestOutcome(ScratchAdmission.Admitted, null, Stopped(overlay, only), []);
        }
        catch (Exception ex)
        {
            // Caught here so the scratch tenant is removed the ordinary way. The endpoint writes its audit entry and
            // lets the exception reach the host's handler, which logs it in full and answers 500, as a plan or an apply does.
            logger.LogWarning("A configuration test failed with {ExceptionType}", ex.GetType().Name);
            return new ConfigTestOutcome(ScratchAdmission.Admitted, null, null, [], Fault: ex);
        }
    }

    private async Task<ConfigTestOutcome> ExecuteCasesAsync(
        ScratchScope scope, JsonElement overlay, IReadOnlyList<string>? only, CancellationToken ct)
    {
        var applied = await ApplyAsync(scope, overlay, ct);
        if (applied.Errors.Count > 0)
        {
            return new ConfigTestOutcome(ScratchAdmission.Admitted, null, null, applied.Errors, applied.Omitted);
        }

        if (AfterOverlay is { } hook)
        {
            await hook(scope, ct);
        }

        var session = scope.Services.GetRequiredService<IDocumentSession>();
        var stored = (await session.Query<ConfigTestCase>().ToListAsync(ct)).OrderBy(c => c.Key, StringComparer.Ordinal).ToList();
        var keys = ConfigTestChoice.Choose([.. stored.Select(c => c.Key)], only, options, out var errors, out var omitted).ToHashSet(StringComparer.Ordinal);
        if (errors.Count > 0)
        {
            return new ConfigTestOutcome(ScratchAdmission.Admitted, null, null, errors, omitted);
        }

        var response = new Response();
        if (keys.Count == 0)
        {
            response.Passed = true;
            response.Notes.Add("There are no test cases to run.");
            return new ConfigTestOutcome(ScratchAdmission.Admitted, null, response, []);
        }

        await RunCasesAsync(scope, [.. stored.Where(c => keys.Contains(c.Key))], response, ct);
        return new ConfigTestOutcome(ScratchAdmission.Admitted, null, response, []);
    }

    /// <summary>The answer for a run that was stopped before its first case: every case it would have run, not run.</summary>
    private Response Stopped(JsonElement overlay, IReadOnlyList<string>? only)
    {
        var response = new Response();
        foreach (var key in ConfigTestChoice.Choose(ConfigTestChoice.KeysIn(overlay), only, options, out _, out _))
        {
            response.Cases.Add(NotRun(key, "The run was stopped before its first case: the request ended or the run's time ran out."));
        }

        response.NotRun = response.Cases.Count;
        response.Notes.Add("The run was stopped before its first case.");
        return response;
    }

    /// <summary>What applying the overlay left to say: why it did not apply, and how many reasons were left out.</summary>
    private sealed record Applied(IReadOnlyList<string> Errors, int Omitted);

    /// <summary>
    /// Applies the overlay as the host. A document that does not apply is the caller's, and its reasons come back. So does
    /// an exception of a kind a document can cause: a value in the wrong shape or form. Any other exception is a fault of
    /// the server or of what the tenant stores, and is left to reach the caller of this method.
    /// </summary>
    private async Task<Applied> ApplyAsync(ScratchScope scope, JsonElement overlay, CancellationToken ct)
    {
        ConfigRunResult applied;
        try
        {
            if (BeforeOverlay is { } before)
            {
                await before(scope, ct);
            }

            applied = await scope.Services.GetRequiredService<ConfigEngine>().ApplyOverlayAsync(overlay, ct);
        }
        catch (Exception ex) when (IsFromDocument(ex))
        {
            logger.LogWarning("Applying the configuration of a test failed on the document with {ExceptionType}", ex.GetType().Name);
            return new Applied([$"The configuration could not be applied in a test run: the document made the server fail with {ex.GetType().Name}."], 0);
        }

        if (applied.StatusCode == 200 && applied.Response.Applied)
        {
            return new Applied([], 0);
        }

        var response = applied.Response;
        var reasons = response.Errors.Concat(response.Refusals)
            .Concat(response.Sections.SelectMany(s => s.Errors.Concat(s.Refusals).Concat(s.Conflicts).Select(e => $"{s.Section}: {e}")))
            .Select(e => ConfigTestText.Clean(e, Shown)!)
            .ToList();
        return reasons.Count == 0
            ? new Applied(["The configuration could not be applied in a test run."], 0)
            : new Applied([.. reasons.Take(ConfigTestChoice.MaxErrors)], Math.Max(0, reasons.Count - ConfigTestChoice.MaxErrors));
    }

    /// <summary>Whether the exception is of a kind a value in the caller's document makes: the wrong shape, form, key or range.</summary>
    private static bool IsFromDocument(Exception ex) =>
        ex is JsonException or FormatException or ArgumentException or KeyNotFoundException or InvalidCastException or OverflowException;

    private async Task RunCasesAsync(ScratchScope scope, List<ConfigTestCase> cases, Response response, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var capture = root.GetRequiredService<OutboundCaptureRegistry>().Find(scope.Slug)
            ?? throw new InvalidOperationException("The scratch run has no capture.");
        using var runner = new WorkflowRunner(
            root, root.GetRequiredService<ILogger<WorkflowRunner>>(), root.GetRequiredService<IConfiguration>(), root.GetRequiredService<WorkflowMetrics>());
        var cancelled = false;
        try
        {
            foreach (var stored in cases)
            {
                if (cancelled)
                {
                    response.Cases.Add(NotRun(stored.Key, "The run was stopped before this case."));
                    continue;
                }

                try
                {
                    response.Cases.Add(await RunCaseAsync(scope, stored, capture, runner, ct));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    response.Cases.Add(NotRun(stored.Key, "The run was stopped before this case finished: the request ended or the run's time ran out."));
                }
            }
        }
        finally
        {
            ForgetNumberBlocks(scope);
        }

        response.Ran = response.Cases.Count(c => !c.NotRun);
        response.Failed = response.Cases.Count(c => !c.NotRun && !c.Passed);
        response.NotRun = response.Cases.Count(c => c.NotRun);
        response.Passed = response.Cases.All(c => c.Passed);
        response.DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private static CaseResult NotRun(string key, string reason) => new() { Key = key, NotRun = true, Reason = reason };

    private async Task<CaseResult> RunCaseAsync(
        ScratchScope scope, ConfigTestCase stored, CaptureState capture, WorkflowRunner runner, CancellationToken ct)
    {
        var notRun = ConfigTestExpectations.NotRunKinds(stored.Body).ToList();
        if (notRun.Count > 0)
        {
            return NotRun(stored.Key, $"This server does not run {string.Join(", ", notRun)} yet.");
        }

        var started = Stopwatch.GetTimestamp();
        var result = new CaseResult { Key = stored.Key };
        try
        {
            await FireAsync(scope, stored.Body, capture, runner, result, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("A configuration test case ended with {ExceptionType}", ex.GetType().Name);
            result.Failures.Add(new CaseFailure("case", "the case to run", $"it ended with {ex.GetType().Name}"));
        }

        try
        {
            await ForgetAsync(scope, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Clearing a configuration test case ended with {ExceptionType}", ex.GetType().Name);
            result.Failures.Add(new CaseFailure("case", "the case cleared", $"clearing it ended with {ex.GetType().Name}"));
        }

        if (AfterCase is { } hook)
        {
            await hook(scope, stored.Key, ct);
        }

        result.Passed = !result.NotRun && result.Failures.Count == 0 && !result.Truncated;
        result.DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return result;
    }

    private async Task FireAsync(
        ScratchScope scope, TestCaseBody body, CaptureState capture, WorkflowRunner runner, CaseResult result, CancellationToken ct)
    {
        capture.Reset();
        foreach (var (slug, answer) in body.Given?.Responses ?? [])
        {
            capture.SetResponse(slug, new CannedResponse(answer?.Status ?? 200, answer?.Body));
        }

        if (body.When?.Type is not { Length: > 0 } type)
        {
            result.Failures.Add(new CaseFailure("when.type", "the type of the entry the event is about", "none given"));
            return;
        }

        var (created, refusals) = await SaveEntryAsync(scope, type, body.When.Data, ct);
        if (created is null)
        {
            result.Failures.Add(new CaseFailure("when", "the entry saved", RefusalText(refusals)));
            return;
        }

        var session = scope.Services.GetRequiredService<IDocumentSession>();
        var sequence = (await session.Events.FetchStreamAsync(created.Id, token: ct)).First().Sequence;
        await scope.Services.GetRequiredService<IWorkflowRunQueue>().EnqueueAsync(created, WorkflowEvents.Created, sequence, ct);

        var drain = await runner.DrainAsync(scope.Slug, new WorkflowDrainLimits { MaxAttempts = options.MaxActionsPerCase, Deadline = options.CaseTimeout }, ct);
        if (drain.Stopped == DrainStop.Cancelled)
        {
            // Only the caller's token ends a drain as Cancelled. The case is not reported on: the run was stopped.
            throw new OperationCanceledException(ct);
        }

        if (drain.Stopped is DrainStop.AttemptCap or DrainStop.Deadline or DrainStop.Held)
        {
            result.Truncated = drain.Stopped == DrainStop.AttemptCap;
            result.Failures.Add(new CaseFailure("drain", "every workflow run finished", drain.Why));
        }

        await ReportAsync(scope, body, capture, result, ct);
    }

    /// <summary>Saves the entry as the system actor, through the checks a save faces. No entry, and why, when they refuse it.</summary>
    private async Task<(barakoCMS.Models.Content? Created, IReadOnlyList<string> Refusals)> SaveEntryAsync(
        ScratchScope scope, string type, Dictionary<string, object>? data, CancellationToken ct)
    {
        var request = new ContentCreateRequest
        {
            ContentType = type,
            Data = Normalised(data),
        };
        var creator = scope.Services.GetRequiredService<IContentCreator>();
        var session = scope.Services.GetRequiredService<IDocumentSession>();
        var caller = new DefaultHttpContext { User = ScheduledRunIdentity.PrincipalOf(null) };
        var refusals = await creator.CheckAsync(request, Guid.Empty, caller, batch: null, ct);
        if (refusals.Count > 0)
        {
            return (null, refusals);
        }

        var created = await creator.StageAsync(request, Guid.Empty, batch: null, ct);
        await session.SaveChangesAsync(ct);
        return (created, []);
    }

    /// <summary>Why a save was refused, in the checks' own words, cleaned and cut, with how many were left out.</summary>
    private static string RefusalText(IReadOnlyList<string> refusals) =>
        "the save was refused: " + string.Join(" ", refusals.Take(MaxRefusals).Select(r => ConfigTestText.Clean(r, 200)))
        + (refusals.Count > MaxRefusals ? $" And {refusals.Count - MaxRefusals} more." : string.Empty);

    /// <summary>The values as a request body would carry them, so a save sees what an API call makes.</summary>
    private static Dictionary<string, object> Normalised(Dictionary<string, object>? data) =>
        data is null
            ? []
            : JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.SerializeToElement(data)) ?? [];

    private async Task ReportAsync(ScratchScope scope, TestCaseBody body, CaptureState capture, CaseResult result, CancellationToken ct)
    {
        var session = scope.Services.GetRequiredService<IDocumentSession>();
        var runs = (await session.Query<WorkflowRun>().ToListAsync(ct)).OrderBy(r => r.CreatedAt).ThenBy(r => r.WorkflowName, StringComparer.Ordinal).ToList();
        var items = capture.Items;
        result.Captured = Captured(items, out var omitted);
        result.Captured.Omitted = omitted;
        result.Runs = [.. runs.Take(MaxRunsListed).Select(Described)];
        result.RunsOmitted = Math.Max(0, runs.Count - MaxRunsListed);

        // A step that failed for want of something the real tenant has is a result about the test tenant, so the case is
        // not run, and nothing the case expects can make it pass.
        if (ConfigTestExpectations.LackedByTestTenant(runs) is { } lack)
        {
            result.NotRun = true;
            result.Reason = $"The test tenant lacks something this case needs, so it was not judged. {lack}";
            return;
        }

        result.Failures.AddRange(ConfigTestExpectations.Check(body.Expect, items, runs));
        if (capture.Truncated)
        {
            result.Truncated = true;
            result.Failures.Add(new CaseFailure("capture", "everything the case sent kept", $"more than {OutboundCaptureLimits.MaxItems} items or {OutboundCaptureLimits.MaxBytes / 1024} KiB were sent, and the rest were dropped"));
        }
    }

    private static CapturedResult Captured(IReadOnlyList<CapturedOutbound> items, out int omitted)
    {
        var captured = new CapturedResult();
        omitted = 0;
        foreach (var item in items)
        {
            var list = item.Kind switch
            {
                "email" => captured.Emails.Count,
                "sms" => captured.Sms.Count,
                _ => captured.Requests.Count,
            };
            if (list >= MaxListedPerKind)
            {
                omitted++;
                continue;
            }

            switch (item.Kind)
            {
                case "email":
                    captured.Emails.Add(new CapturedEmail(Field(item, "to"), Field(item, "subject"), Field(item, "body"), Field(item, "attachments")));
                    break;
                case "sms":
                    captured.Sms.Add(new CapturedSms(Field(item, "to"), Field(item, "message")));
                    break;
                default:
                    var fields = item.Fields.ToDictionary(f => f.Key, f => ConfigTestText.Clean(f.Value, Shown));
                    fields["kind"] = item.Kind;
                    captured.Requests.Add(fields);
                    break;
            }
        }

        return captured;
    }

    private static string? Field(CapturedOutbound item, string name) =>
        ConfigTestText.Clean(item.Fields.GetValueOrDefault(name), ConfigTestText.MaxLength);

    private static RunResult Described(WorkflowRun run) => new(
        ConfigTestText.Clean(run.WorkflowName, 100) ?? string.Empty,
        run.Status.ToString(),
        [.. run.Actions.OrderBy(a => a.Ordinal).Take(MaxStepsPerRun).Select(a => new StepResult(
            ConfigTestText.Clean(a.ActionType, 100) ?? string.Empty, a.Status.ToString(), a.SkippedInTest, ConfigTestText.Clean(a.Error, Shown)))],
        Math.Max(0, run.Actions.Count - MaxStepsPerRun));

    /// <summary>
    /// Removes what a case made, so the next case starts from the configuration alone: its entries, runs, outbox and
    /// delivery rows, and the numbers it took (the counter rows, and the block of numbers this instance holds in memory). Only ever for a
    /// scratch tenant, since the deletes name no tenant of their own.
    /// </summary>
    private async Task ForgetAsync(ScratchScope scope, CancellationToken ct)
    {
        var session = scope.Services.GetRequiredService<IDocumentSession>();
        if (!ScratchTenants.IsScratch(scope.Slug) || !ScratchTenants.IsScratch(TenantScopes.SlugFor(session.TenantId)))
        {
            throw new InvalidOperationException("Only a scratch tenant is cleared between cases.");
        }

        session.EjectAllPendingChanges();
        session.DeleteWhere<barakoCMS.Models.Content>(_ => true);
        session.DeleteWhere<WorkflowRun>(_ => true);
        session.DeleteWhere<OutboxMessage>(_ => true);
        session.DeleteWhere<WebhookDelivery>(_ => true);
        session.QueueSqlCommand($"delete from {session.DocumentStore.Options.DatabaseSchemaName}.{NumberCounterTable.Name} where tenant_id = ?", session.TenantId);
        await session.SaveChangesAsync(ct);
        ForgetNumberBlocks(scope);
    }

    /// <summary>Drops the numbers this instance holds ready for the scratch tenant, so the next one comes from the counter.</summary>
    private void ForgetNumberBlocks(ScratchScope scope) =>
        root.GetRequiredService<HiLoNumberAllocator>().Forget(scope.Services.GetRequiredService<IDocumentSession>().TenantId);
}
