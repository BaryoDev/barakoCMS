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

    private readonly ConfigTestKinds _kinds = root.GetService<ConfigTestKinds>() ?? new ConfigTestKinds();

    private readonly ConfigTestStrays _strays = root.GetService<ConfigTestStrays>() ?? new ConfigTestStrays();

    private const int MaxListedPerKind = 20;

    private const int MaxStepsPerRun = 20;

    /// <summary>The most characters of one error, step error or request field the answer returns.</summary>
    internal const int Shown = 500;

    /// <summary>Tests only: runs in the scratch tenant just before the overlay is applied. What it throws is read as the apply would be.</summary>
    internal Func<ScratchScope, CancellationToken, Task>? BeforeOverlay { get; set; }

    /// <summary>Tests only: runs once the overlay is applied, before the first case.</summary>
    internal Func<ScratchScope, CancellationToken, Task>? AfterOverlay { get; set; }

    /// <summary>Tests only: runs with the case's key once a case has ended and what it made has been removed.</summary>
    internal Func<ScratchScope, string, CancellationToken, Task>? AfterCase { get; set; }

    /// <summary>Tests only: runs with the scratch slug once a run has ended and its tenant has been removed, however it ended.</summary>
    internal Action<string>? Ended { get; set; }

    /// <summary>
    /// Runs the cases of <paramref name="overlay"/> for <paramref name="tenant"/>. <paramref name="queries"/> are the saved
    /// queries of the real tenant that the cases expect the rows of, copied into the scratch tenant once the configuration is applied.
    /// </summary>
    public async Task<ConfigTestOutcome> RunAsync(
        string tenant, Guid? startedBy, JsonElement overlay, IReadOnlyList<string>? only, CancellationToken ct,
        IReadOnlyList<QueryDefinition>? queries = null)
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
                return ExecuteAsync(scope, tenant, overlay, only, queries ?? [], token);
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
        ScratchScope scope, string tenant, JsonElement overlay, IReadOnlyList<string>? only, IReadOnlyList<QueryDefinition> queries, CancellationToken ct)
    {
        try
        {
            return await ExecuteCasesAsync(scope, tenant, overlay, only, queries, ct);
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
        ScratchScope scope, string tenant, JsonElement overlay, IReadOnlyList<string>? only, IReadOnlyList<QueryDefinition> queries, CancellationToken ct)
    {
        var applied = await ApplyAsync(scope, overlay, ct);
        if (applied.Errors.Count > 0)
        {
            return new ConfigTestOutcome(ScratchAdmission.Admitted, null, null, applied.Errors, applied.Omitted);
        }

        await ConfigTestQueries.CopyAsync(scope, queries, ct);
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
            response.Notes.Add(ConfigTestRun.NoCases);
            return new ConfigTestOutcome(ScratchAdmission.Admitted, null, response, []);
        }

        await RunCasesAsync(scope, tenant, [.. stored.Where(c => keys.Contains(c.Key))], response, ct);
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
    /// Applies the overlay as the host. A document that does not apply comes back with the reasons a plan of it gives.
    /// An exception is not caught here: as on a plan or an apply, it is a fault of the server, whatever threw it.
    /// </summary>
    private async Task<Applied> ApplyAsync(ScratchScope scope, JsonElement overlay, CancellationToken ct)
    {
        if (BeforeOverlay is { } before)
        {
            await before(scope, ct);
        }

        var applied = await scope.Services.GetRequiredService<ConfigEngine>().ApplyOverlayAsync(overlay, ct);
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

    private async Task RunCasesAsync(ScratchScope scope, string tenant, List<ConfigTestCase> cases, Response response, CancellationToken ct)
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
                    response.Cases.Add(await RunCaseAsync(scope, tenant, stored, capture, runner, ct));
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

    /// <summary>A module's code was not started because the time of the case was used up: the case was not judged, which is not the same as failed.</summary>
    private static void NotJudged(CaseResult result)
    {
        result.NotRun = true;
        result.Reason = "A module's code was not started, since the time a case has was used up, so the case was not judged.";
    }

    private static CaseResult NotRun(string key, string reason) => new() { Key = key, NotRun = true, Reason = reason };

    private async Task<CaseResult> RunCaseAsync(
        ScratchScope scope, string tenant, ConfigTestCase stored, CaptureState capture, WorkflowRunner runner, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var result = new CaseResult { Key = stored.Key };
        var budget = new CaseBudget(options.CaseTimeout, _strays, tenant);
        try
        {
            await FireAsync(scope, stored.Body, capture, runner, result, budget, ct);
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
        ScratchScope scope, TestCaseBody body, CaptureState capture, WorkflowRunner runner, CaseResult result, CaseBudget budget, CancellationToken ct)
    {
        // The entries the case gives are saved first and fire nothing. What their saves sent, if anything, is not the case's
        // event, so the capture is emptied after them and what a case expects is read from its event alone.
        var (ids, failure) = await ConfigTestEntries.SeedAsync(scope, body.Given, ConfigTestOptions.From(root.GetRequiredService<IConfiguration>()), ct);
        capture.Reset();
        if (failure is not null)
        {
            result.Failures.Add(failure);
            return;
        }

        foreach (var (slug, answer) in body.Given?.Responses ?? [])
        {
            capture.SetResponse(slug, new CannedResponse(answer?.Status ?? 200, answer?.Body));
        }

        if (await RaiseAsync(scope, body.When, ids, budget, ct) is { } refused)
        {
            if (refused.Actual == ConfigTestModuleKinds.NotStarted)
            {
                NotJudged(result);
                return;
            }

            result.Failures.Add(refused);
            return;
        }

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

        await ReportAsync(scope, body, capture, result, ids, budget, ct);
    }

    /// <summary>
    /// Raises the event of the case and queues the workflows it fires. The failure that says why the event did not happen, or null.
    /// A transition and a sweep act in the scratch scope alone, and the sweep is given that scope's session.
    /// </summary>
    private async Task<CaseFailure?> RaiseAsync(
        ScratchScope scope, TestCaseWhen? when, Dictionary<string, Guid> ids, CaseBudget budget, CancellationToken ct)
    {
        switch (when?.Event)
        {
            case "transition":
                return await ConfigTestEvents.TransitionAsync(scope, when, ids, ct);
            case "schedule":
                return await ConfigTestEvents.ScheduleAsync(scope, when, root.GetRequiredService<IConfiguration>(), ct);
        }

        if (when?.Event is { } named and not "save")
        {
            budget.Restart();
            // A kind a module added, or one that no module on this server provides any more, which the case was kept with.
            return _kinds.Event(named) is { } kind && _kinds.EventModule(named) is { } module
                ? await ConfigTestModuleKinds.RaiseAsync(
                    scope, module, named, kind, when, ids, ConfigTestOptions.From(root.GetRequiredService<IConfiguration>()), budget, logger, ct)
                : new CaseFailure("when.event", "an event this server knows", ConfigTestModuleKinds.NoModule);
        }

        var (saved, trigger, why) = await SaveEventEntryAsync(scope, when, ids, ct);
        if (saved is null)
        {
            return why;
        }

        var session = scope.Services.GetRequiredService<IDocumentSession>();
        var sequence = (await session.Events.FetchStreamAsync(saved.Id, token: ct)).Max(e => e.Sequence);
        await scope.Services.GetRequiredService<IWorkflowRunQueue>().EnqueueAsync(saved, trigger, sequence, ct);
        return null;
    }

    /// <summary>
    /// Saves the entry the event is about: a new one of <c>when.type</c>, or one the case gives, saved again with
    /// <c>when.data</c> laid over its values. The trigger the save fires, or the failure that says why nothing was saved.
    /// </summary>
    private static async Task<(barakoCMS.Models.Content? Saved, string Trigger, CaseFailure? Failure)> SaveEventEntryAsync(
        ScratchScope scope, TestCaseWhen? when, Dictionary<string, Guid> ids, CancellationToken ct)
    {
        if (when?.Entry is { } entry && ids.TryGetValue(entry, out var givenId))
        {
            var (updated, why) = await ConfigTestEntries.UpdateAsync(scope, givenId, when.Data, ct);
            return (updated, WorkflowEvents.Updated, updated is null ? Failure(why) : null);
        }

        if (when?.Type is not { Length: > 0 } type)
        {
            return (null, string.Empty, new CaseFailure("when.type", "the type of the entry the event is about", "none given"));
        }

        var (created, refusals) = await ConfigTestEntries.SaveAsync(scope, type, when.Data, ContentStatus.Draft, ct);
        if (created is not null && when.Entry is { } name)
        {
            ids[name] = created.Id;
        }

        return (created, WorkflowEvents.Created, created is null ? Failure(refusals) : null);

        static CaseFailure Failure(IReadOnlyList<string> refusals) => new("when", "the entry saved", ConfigTestEntries.RefusalText(refusals));
    }

    private async Task ReportAsync(
        ScratchScope scope, TestCaseBody body, CaptureState capture, CaseResult result, IReadOnlyDictionary<string, Guid> ids, CaseBudget budget, CancellationToken ct)
    {
        var session = scope.Services.GetRequiredService<IDocumentSession>();
        var runs = (await session.Query<WorkflowRun>().ToListAsync(ct)).OrderBy(r => r.CreatedAt).ThenBy(r => r.WorkflowName, StringComparer.Ordinal).ToList();
        var items = capture.Items;
        var effects = await ConfigTestEffects.ReadAsync(scope, ids, ConfigTestQueries.SlugsOf(body), ct);
        result.Captured = Captured(items, out var omitted);
        result.Captured.Omitted = omitted + effects.AddTo(result.Captured, MaxListedPerKind, Shown);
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

        if (effects.MissingQuery is { } query)
        {
            result.NotRun = true;
            result.Reason = $"The test tenant lacks the saved query '{ConfigTestText.Clean(query, 60)}' this case expects the rows of, so it was not judged. The tenant has no such query, or it is deleted.";
            return;
        }

        var entries = await ConfigTestEntries.OutcomesAsync(scope, ids, ct);
        var found = ConfigTestExpectations.Collect(body.Expect, items, runs, entries, effects);
        if (body.Expect?.Extra is { Count: > 0 })
        {
            // The kinds judged have the time of a case to themselves: what the entries given and the workflows took is not theirs.
            budget.Restart();
            var judged = await ConfigTestModuleKinds.JudgeAsync(
                _kinds, body.Expect, ConfigTestModuleKinds.Judgement(items, effects.Items, runs, entries), budget, logger, ct);
            if (judged.Any(f => f.Actual == ConfigTestModuleKinds.NotStarted))
            {
                NotJudged(result);
                return;
            }

            found.AddRange(judged);
        }

        result.Failures.AddRange(ConfigTestExpectations.Cut(found));

        foreach (var kind in effects.Cut)
        {
            result.Truncated = true;
            result.Failures.Add(new CaseFailure(kind, $"at most {ConfigTestEffects.MaxRead} rows of this kind", $"more than {ConfigTestEffects.MaxRead} were made, and the rest were not read"));
        }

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
    /// delivery rows, its pending builds, and the numbers it took (the counter rows, and the block of numbers this instance holds in memory). Only ever for a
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
        session.DeleteWhere<PendingBuild>(_ => true);
        session.QueueSqlCommand($"delete from {session.DocumentStore.Options.DatabaseSchemaName}.{NumberCounterTable.Name} where tenant_id = ?", session.TenantId);
        await session.SaveChangesAsync(ct);
        ForgetNumberBlocks(scope);
    }

    /// <summary>Drops the numbers this instance holds ready for the scratch tenant, so the next one comes from the counter.</summary>
    private void ForgetNumberBlocks(ScratchScope scope) =>
        root.GetRequiredService<HiLoNumberAllocator>().Forget(scope.Services.GetRequiredService<IDocumentSession>().TenantId);
}
