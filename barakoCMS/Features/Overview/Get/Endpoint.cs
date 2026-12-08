using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Content.Counts;
using barakoCMS.Features.WorkflowRuns;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using WorkflowHealth = barakoCMS.Features.Workflows.GetWorkflowHealth;

namespace barakoCMS.Features.Overview.Get;

/// <summary>
/// GET /api/overview, the rule-based "Today at a glance": counts with a prior period, the things that
/// need a person, and the health strip, from one place so every client agrees.
/// </summary>
/// <remarks>
/// <para>
/// Any signed-in caller may ask. Each part is left null for a caller who lacks what reads it, using
/// the same capabilities the routes behind it ask for: <c>view_workflow_runs</c> for the workflow
/// part, <c>view_monitoring</c> for the health strip, <c>view_audit_log</c> for sign-ins,
/// <c>manage_email_settings</c> for bounces, and content read for the publish counts. The verdict
/// is the worst of the parts the caller sees, so two callers can see different verdicts.
/// </para>
/// <para>
/// Everything is a count or a capped list read for the caller's tenant, never a loaded document set.
/// The rules are in <see cref="OverviewRules"/>. The route is open to a <c>monitor:read</c> key.
/// </para>
/// </remarks>
internal sealed class Endpoint(
    IQuerySession session,
    ICallerCapabilities capabilities,
    IPermissionResolver permissionResolver,
    IBranchScopeGuard branchGuard,
    HealthCheckService healthCheckService,
    TenantContext tenant,
    IServiceProvider services)
    : Endpoint<OverviewRequest, OverviewResponse>
{
    public override void Configure()
    {
        Get("/api/overview"); // authenticated by default, each part checks its own capability
        Description(b => b
            .Produces<OverviewResponse>(200)
            .Produces(400)
            .Produces(401)
            .WithTags("Monitoring"));
    }

    public override async Task HandleAsync(OverviewRequest req, CancellationToken ct)
    {
        if (OverviewRange.Parse(req.Range) is not { } range)
        {
            AddError(r => r.Range, OverviewRange.Refusal);
            ThrowIfAnyErrors();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var results = new List<RuleResult>();

        var mayRuns = await capabilities.HoldsAsync(User, SystemCapabilities.ViewWorkflowRuns, ct);
        var mayMonitor = await capabilities.HoldsAsync(User, SystemCapabilities.ViewMonitoring, ct);
        var mayAudit = await capabilities.HoldsAsync(User, SystemCapabilities.ViewAuditLog, ct);
        var mayMail = await capabilities.HoldsAsync(User, SystemCapabilities.ManageEmailSettings, ct);

        var bounces = services.GetService<IMailBounceSource>();
        var mayReadMail = mayMail && bounces is not null;
        var unresolved = mayReadMail ? await bounces!.CountUnresolvedAsync(tenant.Slug, ct) : 0;

        PeriodCount? failedRuns = null;
        PeriodCount? bounceCount = null;
        PeriodCount? signIns = null;
        WorkflowOverview? workflows = null;
        HealthStripResponse? health = null;

        var publishesDue = await ReadContentAsync(now, results, ct);

        if (mayRuns)
        {
            (failedRuns, workflows) = await ReadWorkflowsAsync(now, range, results, ct);
        }

        if (mayAudit)
        {
            signIns = await SignInsAsync(now, range, ct);
        }

        if (mayReadMail)
        {
            bounceCount = await ReadBouncesAsync(bounces!, unresolved, now, range, results, ct);
        }

        if (mayMonitor)
        {
            health = await ReadHealthAsync(mayReadMail ? unresolved : null, results, ct);
        }

        var items = OverviewRules.Order(results.Where(r => r.Item is not null).Select(r => r.Item!));

        await Send.OkAsync(new OverviewResponse
        {
            Verdict = OverviewRules.Verdict(results.Select(r => r.Status)),
            Headline = OverviewRules.Headline(results),
            GeneratedAt = now,
            Counts = new OverviewCounts
            {
                PublishesDue = publishesDue,
                FailedRuns = failedRuns,
                Bounces = bounceCount,
                SignIns = signIns,
            },
            Workflows = workflows,
            Health = health,
            NeedsYou = items,
        }, ct);
    }

    private async Task<PeriodCount?> ReadContentAsync(DateTimeOffset now, List<RuleResult> results, CancellationToken ct)
    {
        if (await barakoCMS.Infrastructure.Auth.ActingCaller.LoadAsync(session, User, ct) is not { } user)
        {
            return null;
        }

        var reach = await ReachableContent.ForAsync(session, permissionResolver, branchGuard, User, user, null, ct);
        if (reach.Sources.Count == 0) return null;

        var (due, overdue) = await OverviewReads.CountDueAsync(reach.Sources, now, ct);

        results.Add(OverviewRules.OverduePublishes(overdue));
        return new PeriodCount { Current = due, Prior = null };
    }

    private async Task<(PeriodCount Failed, WorkflowOverview Workflows)> ReadWorkflowsAsync(
        DateTimeOffset now, OverviewRange range, List<RuleResult> results, CancellationToken ct)
    {
        var (day, failedRule) = await OverviewReads.FailedRunsAsync(session, now, ct);

        var dayStart = now.AddHours(-range.Hours);
        var priorStart = now.AddHours(-2 * range.Hours);

        // The day is already counted for the workflow part, so the default range reuses it.
        var failedDay = range == OverviewRange.Day
            ? day.Finished - day.Succeeded
            : await session.Query<WorkflowRun>()
                .Where(r => (r.Status == RunStatus.Failed || r.Status == RunStatus.PartiallyFailed)
                    && r.CreatedAt >= dayStart)
                .CountAsync(ct);
        var priorFailed = await session.Query<WorkflowRun>()
            .Where(r => (r.Status == RunStatus.Failed || r.Status == RunStatus.PartiallyFailed)
                && r.CreatedAt >= priorStart && r.CreatedAt < dayStart)
            .CountAsync(ct);

        results.Add(failedRule);

        return (
            new PeriodCount { Current = failedDay, Prior = priorFailed },
            new WorkflowOverview { Runs24h = day.Runs24h, SuccessRate = day.SuccessRate, Verdict = day.Verdict, Summary = day.Summary });
    }

    private async Task<PeriodCount> ReadBouncesAsync(
        IMailBounceSource bounces, int unresolved, DateTimeOffset now, OverviewRange range,
        List<RuleResult> results, CancellationToken ct)
    {
        var count = new PeriodCount
        {
            Current = await bounces.CountAsync(tenant.Slug, now.AddHours(-range.Hours), now, ct),
            Prior = await bounces.CountAsync(
                tenant.Slug, now.AddHours(-2 * range.Hours), now.AddHours(-range.Hours), ct),
        };
        results.Add(OverviewRules.Bounces(unresolved));
        return count;
    }

    private async Task<PeriodCount> SignInsAsync(DateTimeOffset now, OverviewRange range, CancellationToken ct)
    {
        // AuditEvent is one table for the deployment, so the tenant is filtered here and not by the session.
        var slug = tenant.Slug;
        var from = now.UtcDateTime.AddHours(-range.Hours);
        var before = now.UtcDateTime.AddHours(-2 * range.Hours);
        var current = await session.Query<AuditEvent>()
            .Where(e => e.TenantSlug == slug && e.Action == "auth.login.succeeded" && e.CreatedAt >= from)
            .CountAsync(ct);
        var prior = await session.Query<AuditEvent>()
            .Where(e => e.TenantSlug == slug && e.Action == "auth.login.succeeded" && e.CreatedAt >= before && e.CreatedAt < from)
            .CountAsync(ct);
        return new PeriodCount { Current = current, Prior = prior };
    }

    private async Task<HealthStripResponse> ReadHealthAsync(int? unresolvedBounces, List<RuleResult> results, CancellationToken ct)
    {
        var report = await healthCheckService.CheckHealthAsync(ct);
        var version = User.HasClaim("auth_method", "apikey") ? null : Monitoring.Meta.Endpoint.ReadVersion();
        var strip = new List<RuleResult> { OverviewRules.Api(version) };

        if (report.Entries.TryGetValue("Database", out var database))
            strip.Add(OverviewRules.Database(database.Status, (long)database.Duration.TotalMilliseconds));
        if (report.Entries.TryGetValue("Disk Space", out var disk))
            strip.Add(OverviewRules.Storage(disk.Status));
        if (unresolvedBounces is { } waiting)
            strip.Add(OverviewRules.Mail(waiting));
        if (report.Entries.TryGetValue(barakoCMS.Infrastructure.Health.WorkflowProjectionHealthCheck.Name, out var runner))
            strip.Add(OverviewRules.Runner(runner.Status));

        results.AddRange(strip);
        return new HealthStripResponse
        {
            Verdict = OverviewRules.Verdict(strip.Select(r => r.Status)),
            Items = strip.Select(r => r.Strip!).ToList(),
        };
    }
}
