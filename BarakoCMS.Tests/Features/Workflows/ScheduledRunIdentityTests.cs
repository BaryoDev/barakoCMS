using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config;
using BarakoCMS.Tests.Features.Connectors;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// A workflow on a clock runs as the user who last saved it, and the run asks again at every attempt
/// whether that user still may do what its steps do.
/// </summary>
/// <remarks>
/// Each test fires the clock itself with a time of its own, ten days ahead of the real one, so the
/// host's own scheduler never reaches the definition and a run is found by the time it was due.
/// The runner is stopped while a test queues and drains, so the run is not claimed by another thread.
/// </remarks>
[Collection("Integration2")]
public class ScheduledRunIdentityTests(IntegrationTestFixture factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTime Base = DateTime.UtcNow.Date.AddDays(10);

    private static DateTime FirstDue => Base;

    private static DateTime SecondDue => Base.AddDays(1);

    private async Task<ForEachFlow> FlowAsync(SensitivityLevel level = SensitivityLevel.Sensitive, Action<WorkflowDefinition>? target = null)
    {
        var flow = new ForEachFlow(factory) { NameLevel = level };
        await flow.SeedStudentsAsync(null, flow.Student("One"), flow.Student("Two"));
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync(target);
        return flow;
    }

    /// <summary>A user whose role reads the students, may run workflows and sees Sensitive fields: the saver.</summary>
    private async Task<(Guid User, Guid Role)> SaverAsync(ForEachFlow flow)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = "sr" + Guid.NewGuid().ToString("n")[..10],
            SystemCapabilities = [SystemCapabilities.ManageWorkflows, SystemCapabilities.RunWorkflows, SystemCapabilities.ViewSensitive],
            Permissions = [new ContentTypePermission
            {
                ContentTypeSlug = flow.Students,
                Read = new PermissionRule { Enabled = true, ReadableFields = ["Name", "Fails"] },
                Update = new PermissionRule { Enabled = true },
            }],
        };
        var user = new User { Id = Guid.NewGuid(), Username = role.Name, Email = role.Name + "@example.com", RoleIds = [role.Id] };

        await using var session = flow.Store.LightweightSession();
        session.Store(role);
        session.Store(user);
        await session.SaveChangesAsync(Ct);
        return (user.Id, role.Id);
    }

    private async Task<WorkflowDefinition> StoreClockAsync(ForEachFlow flow, Guid? savedBy, string? savedIn = "default")
    {
        var workflow = new WorkflowDefinition
        {
            Id = Guid.NewGuid(),
            Name = WorkflowStopHarness.NewName("sri"),
            TriggerContentType = flow.Students,
            TriggerContentTypes = [flow.Students],
            TriggerEvent = WorkflowEvents.Schedule,
            TriggerEvents = [WorkflowEvents.Schedule],
            Schedule = "0 0 * * *",
            ScheduleTimeZone = "UTC",
            ScheduleArmedAt = Base.AddHours(-14),
            LastSavedBy = savedBy,
            LastSavedInTenant = savedBy is null ? null : savedIn,
            Actions = [new WorkflowAction
            {
                Type = ForEachTargets.Type,
                Parameters = new() { ["Query"] = flow.QuerySlug, ["Workflow"] = flow.TargetName },
                Capture = ["matched", "staged"],
            }],
        };

        await using var session = flow.Store.LightweightSession();
        session.Store(workflow);
        await session.SaveChangesAsync(Ct);
        return workflow;
    }

    /// <summary>Fires the clock for the time given, then runs the run it queued for this workflow.</summary>
    private async Task<WorkflowRun> FireAndRunAsync(ForEachFlow flow, WorkflowDefinition workflow, DateTime due)
    {
        WorkflowRun run = null!;
        await flow.Harness.WithHostedRunnerPausedAsync(async () =>
        {
            await using (var session = flow.Store.LightweightSession())
            {
                await WorkflowSchedule.FireDueAsync(
                    session, new WorkflowMetrics(Prometheus.Metrics.NewCustomRegistry()), due.AddSeconds(30), null, Ct);
            }

            var queued = (await flow.Harness.RunsOfAsync(workflow.Id)).Single(r => r.ScheduledFor == due);
            await flow.Harness.DrainAsync(queued.Id);
            run = await flow.Harness.LoadRunAsync(queued.Id);
        });
        return run;
    }

    private async Task ChangeUserAsync(Guid user, Action<User> change)
    {
        await using var session = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var stored = await session.LoadAsync<User>(user, Ct);
        change(stored!);
        session.Store(stored!);
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_sweep_over_non_public_data_succeeds_as_the_saver_and_the_run_and_audit_name_them()
    {
        var flow = await FlowAsync();
        var (saver, _) = await SaverAsync(flow);
        var workflow = await StoreClockAsync(flow, saver);

        var run = await FireAndRunAsync(flow, workflow, FirstDue);

        run.RunAsUserId.Should().Be(saver);
        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        run.Actions[0].Outputs.Should().Contain("staged", "2");
        (await flow.StagedAsync()).Should().HaveCount(2);
        var audit = await flow.Harness.AuditOfAsync("workflow.fan-out", flow.TargetId);
        audit.Should().NotBeEmpty();
        audit.Should().OnlyContain(a => a.ActorUserId == saver);
    }

    [Fact]
    public async Task The_same_run_fails_with_a_reason_after_the_saver_loses_the_role_and_writes_nothing()
    {
        var flow = await FlowAsync();
        var (saver, _) = await SaverAsync(flow);
        var workflow = await StoreClockAsync(flow, saver);
        var first = await FireAndRunAsync(flow, workflow, FirstDue);
        first.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, first.Actions[0].Error);
        var stagedBefore = (await flow.StagedAsync()).Count;
        var auditBefore = (await flow.Harness.AuditOfAsync("workflow.fan-out", flow.TargetId)).Count;
        stagedBefore.Should().BeGreaterThan(0);

        await ChangeUserAsync(saver, u => u.RoleIds = []);
        var second = await FireAndRunAsync(flow, workflow, SecondDue);

        second.Status.Should().Be(RunStatus.Failed);
        second.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        second.Actions[0].Error.Should().Contain("acts as the user who last saved this workflow").And.Contain("no longer holds what the steps need");
        second.Actions[0].Error.Should().Contain("The user this workflow runs as can no longer")
            .And.NotContain("you cannot save", "the run failure is not said to the person saving");
        (await flow.StagedAsync()).Should().HaveCount(stagedBefore, "a run that did not start stages nothing");
        (await flow.Harness.AuditOfAsync("workflow.fan-out", flow.TargetId)).Should().HaveCount(auditBefore);
    }

    [Fact]
    public async Task A_right_given_back_lets_the_next_run_through_because_nothing_is_kept_between_runs()
    {
        var flow = await FlowAsync();
        var (saver, role) = await SaverAsync(flow);
        var workflow = await StoreClockAsync(flow, saver);
        await ChangeUserAsync(saver, u => u.RoleIds = []);
        (await FireAndRunAsync(flow, workflow, FirstDue)).Actions[0].Status.Should().Be(AttemptStatus.Failed);

        await ChangeUserAsync(saver, u => u.RoleIds = [role]);
        var second = await FireAndRunAsync(flow, workflow, SecondDue);

        second.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, second.Actions[0].Error);
    }

    [Fact]
    public async Task A_saver_who_was_deleted_fails_the_run_with_a_reason_and_writes_nothing()
    {
        var flow = await FlowAsync();
        var (saver, _) = await SaverAsync(flow);
        var workflow = await StoreClockAsync(flow, saver);
        await using (var session = flow.Store.LightweightSession())
        {
            session.Delete<User>(saver);
            await session.SaveChangesAsync(Ct);
        }

        var run = await FireAndRunAsync(flow, workflow, FirstDue);

        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Error.Should().Contain("no longer exists");
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_saver_who_was_blocked_fails_the_run_with_a_reason_and_writes_nothing()
    {
        var flow = await FlowAsync();
        var (saver, _) = await SaverAsync(flow);
        var workflow = await StoreClockAsync(flow, saver);
        await ChangeUserAsync(saver, u => u.BlockedAt = DateTime.UtcNow);

        var run = await FireAndRunAsync(flow, workflow, FirstDue);

        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Error.Should().Contain("is blocked");
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_definition_with_no_saver_keeps_the_visitor_read_so_a_public_sweep_runs_and_a_sensitive_one_fails()
    {
        var open = await FlowAsync(SensitivityLevel.Public);
        var openWorkflow = await StoreClockAsync(open, savedBy: null);
        var closed = await FlowAsync(SensitivityLevel.Sensitive);
        var closedWorkflow = await StoreClockAsync(closed, savedBy: null);

        var openRun = await FireAndRunAsync(open, openWorkflow, FirstDue);
        var closedRun = await FireAndRunAsync(closed, closedWorkflow, FirstDue);

        openRun.RunAsUserId.Should().BeNull();
        openRun.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, openRun.Actions[0].Error);
        (await open.StagedAsync()).Should().HaveCount(2);
        var openAudit = await open.Harness.AuditOfAsync("workflow.fan-out", open.TargetId);
        openAudit.Should().NotBeEmpty();
        openAudit.Should().OnlyContain(a => a.ActorUserId == null);
        closedRun.RunAsUserId.Should().BeNull();
        closedRun.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        closedRun.Actions[0].Error.Should().NotContain("acts as the user who last saved");
        (await closed.StagedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_saver_recorded_in_another_tenant_gives_the_run_no_identity()
    {
        var flow = await FlowAsync(SensitivityLevel.Public);
        var (saver, _) = await SaverAsync(flow);
        var workflow = await StoreClockAsync(flow, saver, savedIn: "some-other-tenant");

        var run = await FireAndRunAsync(flow, workflow, FirstDue);

        run.RunAsUserId.Should().BeNull();
        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
    }

    [Fact]
    public async Task An_event_run_acts_as_it_did_before_whatever_a_definition_records()
    {
        var gone = Guid.NewGuid();
        var flow = await FlowAsync(SensitivityLevel.Public, target: w =>
        {
            w.LastSavedBy = gone;
            w.LastSavedInTenant = "default";
        });
        var parentEntry = await flow.ParentEntryAsync();

        var run = await flow.RunParentAsync(parentEntry, flow.Step());

        run.RunAsUserId.Should().BeNull();
        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        var audit = await flow.Harness.AuditOfAsync("workflow.fan-out", flow.TargetId);
        audit.Should().NotBeEmpty();
        audit.Should().OnlyContain(a => a.ActorUserId == null);
        (await flow.StagedAsync()).Should().NotBeEmpty().And.OnlyContain(r => r.RunAsUserId == null);
    }

    [Fact]
    public async Task A_run_the_queue_makes_for_an_event_or_a_manual_start_never_copies_the_saver()
    {
        var definition = new WorkflowDefinition
        {
            Id = Guid.NewGuid(), Name = WorkflowStopHarness.NewName("sri-event"), TriggerContentType = "page", TriggerEvent = WorkflowEvents.Created,
            LastSavedBy = Guid.NewGuid(), LastSavedInTenant = "default",
            Actions = [new WorkflowAction { Type = WorkflowStopHarness.Counting }],
        };
        using var scope = factory.Services.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<IWorkflowRunQueue>();

        var run = queue.StageManual(definition, new Content { Id = Guid.NewGuid(), ContentType = "page" }, runId: null, startedBy: null);

        run.RunAsUserId.Should().BeNull();
        run.RunAsContentTypes.Should().BeNull();
    }

    [Fact]
    public async Task A_person_who_saves_a_workflow_is_recorded_and_a_request_cannot_name_somebody_else()
    {
        var harness = new WorkflowStopHarness(factory);
        var admin = await harness.AdminAsync();
        var adminId = Guid.Parse(new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler()
            .ReadJwtToken(admin.DefaultRequestHeaders.Authorization!.Parameter!)
            .Claims.First(c => c.Type == "UserId").Value);
        var name = WorkflowStopHarness.NewName("sri-http");

        var created = await admin.PostAsJsonAsync("/api/workflows", new
        {
            name, triggerContentType = WorkflowStopHarness.NewName("page"), triggerEvent = "Created",
            lastSavedBy = Guid.NewGuid(), lastSavedInTenant = "elsewhere",
            actions = new[] { new { type = "Email", parameters = new Dictionary<string, string> { ["To"] = "a@b.com", ["Subject"] = "s", ["Body"] = "b" } } },
        }, Ct);
        var body = await created.Content.ReadAsStringAsync(Ct);
        created.IsSuccessStatusCode.Should().BeTrue(body);
        var id = JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();

        var stored = await harness.LoadWorkflowAsync(id);

        stored!.LastSavedBy.Should().Be(adminId);
        stored.LastSavedInTenant.Should().Be("default");
        JsonDocument.Parse(body).RootElement.GetProperty("lastSavedBy").GetGuid().Should().Be(adminId);
    }

    [Fact]
    public async Task A_run_is_judged_for_every_content_type_the_workflow_fired_on_when_it_was_queued()
    {
        var flow = await FlowAsync(SensitivityLevel.Public);
        var (saver, _) = await SaverAsync(flow);
        var other = TypeName();
        var workflow = new WorkflowDefinition
        {
            Id = Guid.NewGuid(),
            Name = WorkflowStopHarness.NewName("sri-types"),
            TriggerContentType = flow.Students,
            TriggerContentTypes = [flow.Students, other],
            TriggerEvent = WorkflowEvents.Schedule,
            TriggerEvents = [WorkflowEvents.Schedule],
            Schedule = "0 0 * * *",
            ScheduleTimeZone = "UTC",
            ScheduleArmedAt = Base.AddHours(-14),
            LastSavedBy = saver,
            LastSavedInTenant = "default",
            Actions = [new WorkflowAction { Type = "UpdateField", Parameters = new() { ["Field"] = "data.Seen", ["Value"] = "yes" } }],
        };
        await using (var session = flow.Store.LightweightSession())
        {
            session.Store(workflow);
            await session.SaveChangesAsync(Ct);
        }

        var run = await FireAndRunAsync(flow, workflow, FirstDue);

        run.RunAsContentTypes.Should().BeEquivalentTo([flow.Students, other]);
        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Error.Should().Contain("no longer holds what the steps need").And.Contain($"update '{other}' entries");
    }

    [Fact]
    public async Task Runs_a_sweep_stages_act_as_the_saver_and_fail_once_the_saver_loses_the_right()
    {
        var flow = await FlowAsync(SensitivityLevel.Public, target: w =>
            w.Actions = [new WorkflowAction { Type = "UpdateField", Parameters = new() { ["Field"] = "data.Seen", ["Value"] = "yes" } }]);
        var (saver, _) = await SaverAsync(flow);
        var workflow = await StoreClockAsync(flow, saver);
        List<WorkflowRun> children = [];

        await flow.Harness.WithHostedRunnerPausedAsync(async () =>
        {
            await using (var session = flow.Store.LightweightSession())
            {
                await WorkflowSchedule.FireDueAsync(
                    session, new WorkflowMetrics(Prometheus.Metrics.NewCustomRegistry()), FirstDue.AddSeconds(30), null, Ct);
            }

            var parent = (await flow.Harness.RunsOfAsync(workflow.Id)).Single(r => r.ScheduledFor == FirstDue);
            await flow.Harness.DrainAsync(parent.Id);
            children = await flow.StagedAsync();

            await ChangeUserAsync(saver, u => u.RoleIds = []);
            await flow.Harness.DrainAsync([.. children.Select(c => c.Id)]);
        });

        children.Should().HaveCount(2);
        children.Should().OnlyContain(c => c.RunAsUserId == saver);
        var finished = await flow.StagedAsync();
        finished.Should().OnlyContain(c => c.Status == RunStatus.Failed);
        finished.Select(c => c.Actions[0].Error).Should().OnlyContain(e => e!.Contains("can no longer update"));
        await using var read = flow.Store.QuerySession();
        var students = await read.Query<Content>().Where(c => c.ContentType == flow.Students).ToListAsync(Ct);
        students.Should().NotBeEmpty();
        students.Should().OnlyContain(c => !c.Data.ContainsKey("Seen"));
    }

    [Fact]
    public async Task An_imported_failed_run_is_not_retried_by_the_route_or_run_by_the_runner_and_writes_nothing()
    {
        var harness = new WorkflowStopHarness(factory);
        var admin = await harness.AdminAsync();
        var workflowId = await harness.StoreWorkflowAsync(w => w.Actions =
            [new WorkflowAction { Type = "UpdateField", Parameters = new() { ["Field"] = "data.Seen", ["Value"] = "yes" } }]);
        var contentId = await harness.StoreContentAsync();

        WorkflowActionAttempt Step(AttemptStatus status) => new()
        {
            ActionType = "UpdateField", Parameters = new() { ["Field"] = "data.Seen", ["Value"] = "yes" }, Status = status,
            Attempts = status == AttemptStatus.Failed ? 1 : 0, Retryable = true, CompletedAt = status == AttemptStatus.Failed ? DateTimeOffset.UtcNow : null,
            Error = status == AttemptStatus.Failed ? "failed at the source" : null,
        };

        try
        {
            await harness.WithHostedRunnerPausedAsync(async () =>
            {
                // A run that failed at the source and has no user to act as, as an import writes it.
                var failed = await harness.SeedRunAsync(workflowId, contentId, [Step(AttemptStatus.Failed)], shape: r => r.Imported = true);
                var retry = await admin.PostAsync($"/api/workflow-runs/{failed.Id}/actions/0/retry", null, Ct);

                retry.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await retry.Content.ReadAsStringAsync(Ct)).Should().Contain(ScheduledRunIdentity.ImportedRunRefusal);
                (await harness.LoadRunAsync(failed.Id)).Actions[0].Status.Should().Be(AttemptStatus.Failed, "nothing was queued");

                // Whatever queues an attempt of it (an older retry, a stored row) still meets the runner, which refuses it before the step is built.
                var queued = await harness.SeedRunAsync(workflowId, contentId, [Step(AttemptStatus.Pending)], shape: r => r.Imported = true);
                await harness.DrainAsync(queued.Id);

                var after = await harness.LoadRunAsync(queued.Id);
                after.Actions[0].Status.Should().Be(AttemptStatus.Failed);
                after.Actions[0].Error.Should().Be(ScheduledRunIdentity.ImportedRunRefusal);
                after.Actions[0].Retryable.Should().BeFalse();
            });

            await using var read = harness.Store.QuerySession();
            (await read.LoadAsync<Content>(contentId, Ct))!.Data.Should().NotContainKey("Seen", "an imported run writes nothing, as the source user or as the system");
        }
        finally
        {
            await harness.RemoveSeededAsync();
        }
    }

    private async Task<(string Slug, Guid User)> MemberAsync(MembershipStatus? membership, TenantStatus tenant = TenantStatus.Active)
    {
        var slug = QueryKit.Tenant();
        var user = new User { Id = Guid.NewGuid(), Username = "mb" + Guid.NewGuid().ToString("n")[..10], Email = Guid.NewGuid().ToString("n")[..10] + "@example.com" };
        var store = factory.Services.GetRequiredService<IDocumentStore>();
        await using (var global = store.LightweightSession())
        {
            global.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, Status = tenant });
            global.Store(user);
            await global.SaveChangesAsync(Ct);
        }

        if (membership is { } status)
        {
            await using var inTenant = store.LightweightSession(slug);
            inTenant.Store(new Membership { Id = Guid.NewGuid(), UserId = user.Id, TenantSlug = slug, Status = status });
            await inTenant.SaveChangesAsync(Ct);
        }

        return (slug, user.Id);
    }

    /// <summary>Asks the judge as a run in <paramref name="slug"/> would, with the session of that tenant.</summary>
    private async Task<string?> RefusalInAsync(string? slug, Guid user, TenancyOptions? tenancy = null)
    {
        var store = factory.Services.GetRequiredService<IDocumentStore>();
        await using var session = slug is null ? store.LightweightSession() : store.LightweightSession(slug);
        using var scope = factory.Services.CreateScope();
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(), WorkflowDefinitionId = Guid.NewGuid(), WorkflowName = "judged", TriggerEvent = WorkflowEvents.Schedule,
            RunAsUserId = user,
        };

        return await ScheduledRunIdentity.RefusalAsync(new TenantServices(scope.ServiceProvider, session, tenancy), run, user, Ct);
    }

    /// <summary>The scope's services, but with the session of the tenant a run is in and the mode a test names.</summary>
    private sealed class TenantServices(IServiceProvider inner, IDocumentSession session, TenancyOptions? tenancy) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IDocumentSession) ? session
            : serviceType == typeof(TenancyOptions) ? tenancy
            : inner.GetService(serviceType);
    }

    [Fact]
    public async Task A_member_of_an_active_tenant_is_let_through_and_a_suspended_or_missing_membership_is_refused()
    {
        var (active, activeUser) = await MemberAsync(MembershipStatus.Active);
        var (suspended, suspendedUser) = await MemberAsync(MembershipStatus.Suspended);
        var (removed, removedUser) = await MemberAsync(MembershipStatus.Removed);
        var (none, noneUser) = await MemberAsync(membership: null);

        (await RefusalInAsync(active, activeUser)).Should().BeNull();
        (await RefusalInAsync(suspended, suspendedUser)).Should().Contain("has no active membership in this tenant");
        (await RefusalInAsync(removed, removedUser)).Should().Contain("has no active membership in this tenant");
        (await RefusalInAsync(none, noneUser)).Should().Contain("has no active membership in this tenant");
    }

    [Fact]
    public async Task A_user_of_a_tenant_that_is_not_active_is_refused()
    {
        var (slug, user) = await MemberAsync(MembershipStatus.Active, TenantStatus.Suspended);

        (await RefusalInAsync(slug, user)).Should().Contain("not active");
    }

    [Fact]
    public async Task In_multi_mode_the_default_partition_and_an_unregistered_slug_refuse_a_run_as_a_token_would()
    {
        var multi = new TenancyOptions { Mode = TenancyMode.Multi };
        var (active, activeUser) = await MemberAsync(MembershipStatus.Active);

        (await RefusalInAsync(null, activeUser, multi)).Should().Contain("Tenancy:Mode is Multi");
        (await RefusalInAsync(QueryKit.Tenant(), activeUser, multi)).Should().Contain("Tenancy:Mode is Multi");
        (await RefusalInAsync(active, activeUser, multi)).Should().BeNull();
        (await RefusalInAsync(null, activeUser, new TenancyOptions())).Should().BeNull("in Single mode the default partition needs no membership");
    }

    private static Guid UserOf(HttpClient client) =>
        Guid.Parse(new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler()
            .ReadJwtToken(client.DefaultRequestHeaders.Authorization!.Parameter!)
            .Claims.First(c => c.Type == "UserId").Value);

    private static object ClockedBody(string name, string type, bool enabled, string field = "data.Seen") => new
    {
        name, triggerContentType = type, triggerContentTypes = new[] { type }, triggerEvent = WorkflowEvents.Schedule,
        triggerEvents = new[] { WorkflowEvents.Schedule }, schedule = "0 0 * * *", scheduleTimeZone = "UTC", enabled,
        actions = new[] { new { type = "UpdateField", parameters = new Dictionary<string, string> { ["Field"] = field, ["Value"] = "yes" } } },
    };

    private async Task<Guid> CreateClockedAsync(HttpClient client, string type, bool enabled)
    {
        var response = await client.PostAsJsonAsync("/api/workflows", ClockedBody(WorkflowStopHarness.NewName("sri-http"), type, enabled), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.IsSuccessStatusCode.Should().BeTrue(text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task A_workflow_saved_again_by_another_person_runs_as_that_person()
    {
        var callers = new ConfigCallers(factory);
        var first = await callers.SuperAdminAsync(null);
        var second = await callers.SuperAdminAsync(null);
        var type = TypeName();
        var id = await CreateClockedAsync(first, type, enabled: false);
        var harness = new WorkflowStopHarness(factory);
        (await harness.LoadWorkflowAsync(id))!.LastSavedBy.Should().Be(UserOf(first));

        var put = await second.PutAsJsonAsync($"/api/workflows/{id}", ClockedBody(WorkflowStopHarness.NewName("sri-http"), type, false, "data.Other"), Ct);

        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync(Ct));
        var stored = await harness.LoadWorkflowAsync(id);
        stored!.LastSavedBy.Should().Be(UserOf(second));
        stored.LastSavedInTenant.Should().Be("default");
        UserOf(second).Should().NotBe(UserOf(first));
    }

    [Fact]
    public async Task A_save_that_is_refused_keeps_the_previous_saver_and_steps()
    {
        var callers = new ConfigCallers(factory);
        var admin = await callers.SuperAdminAsync(null);
        var weak = await callers.ClientAsync(null, [await callers.RoleAsync(SystemCapabilities.ManageWorkflows)]);
        var type = TypeName();
        var id = await CreateClockedAsync(admin, type, enabled: false);
        var harness = new WorkflowStopHarness(factory);

        var put = await weak.PutAsJsonAsync($"/api/workflows/{id}", ClockedBody(WorkflowStopHarness.NewName("sri-http"), type, false, "data.Other"), Ct);

        put.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var stored = await harness.LoadWorkflowAsync(id);
        stored!.LastSavedBy.Should().Be(UserOf(admin));
        stored.Actions.Should().ContainSingle().Which.Parameters["Field"].Should().Be("data.Seen");
    }

    [Fact]
    public async Task A_configuration_apply_by_a_person_records_that_person_in_the_tenant()
    {
        var callers = new ConfigCallers(factory);
        var tenant = await callers.TenantAsync();
        var type = TypeName();
        await callers.StoreInTenantAsync(tenant, QueryKit.Type(type, QueryKit.Field("Title")));
        var first = await callers.SuperAdminAsync(tenant);
        var second = await callers.SuperAdminAsync(tenant);
        var name = WorkflowStopHarness.NewName("sri-cfg");
        object Document(string value) => new
        {
            version = 1,
            workflows = new Dictionary<string, object>
            {
                [name] = new
                {
                    triggerContentTypes = new[] { type },
                    triggerEvents = new[] { WorkflowEvents.Created },
                    actions = new[] { new { type = "Webhook", parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/" + value } } },
                },
            },
        };

        (await ConfigCallers.ApplyAsync(first, Document("a"))).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var afterFirst = (await callers.InTenantAsync(tenant, q => q.Query<WorkflowDefinition>().ToListAsync(Ct)))!.Single(w => w.Name == name);
        (await ConfigCallers.ApplyAsync(second, Document("b"))).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var afterSecond = (await callers.InTenantAsync(tenant, q => q.Query<WorkflowDefinition>().ToListAsync(Ct)))!.Single(w => w.Name == name);

        afterFirst.LastSavedBy.Should().Be(UserOf(first));
        afterFirst.LastSavedInTenant.Should().Be(tenant);
        afterSecond.LastSavedBy.Should().Be(UserOf(second));
        afterSecond.LastSavedInTenant.Should().Be(tenant);
    }

    [Fact]
    public async Task A_save_by_a_service_principal_key_clears_the_saver()
    {
        var callers = new ConfigCallers(factory);
        var admin = await callers.SuperAdminAsync(null);
        var type = TypeName();
        var id = await CreateClockedAsync(admin, type, enabled: false);
        var harness = new WorkflowStopHarness(factory);
        (await harness.LoadWorkflowAsync(id))!.LastSavedBy.Should().Be(UserOf(admin));
        var secret = await PrincipalKeyAsync(UserOf(admin));
        var key = factory.CreateClient();
        key.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
        key.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"10.93.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}");

        var put = await key.PutAsJsonAsync($"/api/workflows/{id}", new
        {
            name = WorkflowStopHarness.NewName("sri-key"), triggerContentType = type, triggerEvent = "Created",
            actions = new[] { new { type = "Email", parameters = new Dictionary<string, string> { ["To"] = "a@b.com", ["Subject"] = "s", ["Body"] = "b" } } },
        }, Ct);

        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync(Ct));
        var stored = await harness.LoadWorkflowAsync(id);
        stored!.LastSavedBy.Should().BeNull();
        stored.LastSavedInTenant.Should().BeNull();
    }

    /// <summary>A key of a service principal that holds manage_workflows, which acts as no user.</summary>
    private async Task<string> PrincipalKeyAsync(Guid creator)
    {
        var callers = new ConfigCallers(factory);
        var role = await callers.RoleAsync(SystemCapabilities.ManageWorkflows);
        var principal = new ServicePrincipal
        {
            Id = Guid.NewGuid(), TenantSlug = Tenant.DefaultSlug, Name = "sri" + Guid.NewGuid().ToString("n")[..8],
            CreatedBy = creator, RoleIds = [role],
        };
        var secret = "bcms_" + Guid.NewGuid().ToString("N");
        await using var session = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(principal);
        session.Store(new ApiKey
        {
            Id = Guid.NewGuid(), Name = "sri-key", KeyHash = ApiKeyService.Hash(secret), Prefix = secret[..12], UserId = creator,
            ServicePrincipalId = principal.Id, TenantSlug = Tenant.DefaultSlug, Scopes = ["cap:" + SystemCapabilities.ManageWorkflows],
            ContentTypes = [],
        });
        await session.SaveChangesAsync(Ct);
        return secret;
    }

    [Fact]
    public async Task Switching_a_clocked_workflow_on_is_judged_like_a_save_and_the_one_who_switches_it_on_becomes_the_saver()
    {
        var callers = new ConfigCallers(factory);
        var admin = await callers.SuperAdminAsync(null);
        var weak = await callers.ClientAsync(null, [await callers.RoleAsync(SystemCapabilities.ManageWorkflows)]);
        var other = await callers.SuperAdminAsync(null);
        var type = TypeName();
        var id = await CreateClockedAsync(admin, type, enabled: false);
        var harness = new WorkflowStopHarness(factory);

        var refused = await weak.PutAsJsonAsync($"/api/workflows/{id}/enabled", new { enabled = true }, Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var kept = await harness.LoadWorkflowAsync(id);
        kept!.Enabled.Should().BeFalse();
        kept.LastSavedBy.Should().Be(UserOf(admin));

        var allowed = await other.PutAsJsonAsync($"/api/workflows/{id}/enabled", new { enabled = true }, Ct);

        allowed.IsSuccessStatusCode.Should().BeTrue(await allowed.Content.ReadAsStringAsync(Ct));
        var on = await harness.LoadWorkflowAsync(id);
        on!.Enabled.Should().BeTrue();
        on.LastSavedBy.Should().Be(UserOf(other));
        on.LastSavedInTenant.Should().Be("default");
    }

    [Fact]
    public async Task Switching_a_clocked_workflow_off_changes_no_saver_even_for_a_caller_without_the_step_rights()
    {
        var callers = new ConfigCallers(factory);
        var admin = await callers.SuperAdminAsync(null);
        var weak = await callers.ClientAsync(null, [await callers.RoleAsync(SystemCapabilities.ManageWorkflows)]);
        var id = await CreateClockedAsync(admin, TypeName(), enabled: true);
        var harness = new WorkflowStopHarness(factory);

        var off = await weak.PutAsJsonAsync($"/api/workflows/{id}/enabled", new { enabled = false }, Ct);

        off.IsSuccessStatusCode.Should().BeTrue(await off.Content.ReadAsStringAsync(Ct));
        var stored = await harness.LoadWorkflowAsync(id);
        stored!.Enabled.Should().BeFalse();
        stored.LastSavedBy.Should().Be(UserOf(admin));
    }

    private static string TypeName() => QueryKit.TypeName();
}
