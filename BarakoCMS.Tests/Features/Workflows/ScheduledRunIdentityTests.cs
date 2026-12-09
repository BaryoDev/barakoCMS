using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.Tests.Features.Connectors;
using barakoCMS.Features.Workflows;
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
[Collection("Integration1")]
public class ScheduledRunIdentityTests(IntegrationTestFixture factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTime Base = DateTime.UtcNow.Date.AddDays(10);

    private static DateTime FirstDue => Base;

    private static DateTime SecondDue => Base.AddDays(1);

    private async Task<ForEachFlow> FlowAsync(SensitivityLevel level = SensitivityLevel.Sensitive)
    {
        var flow = new ForEachFlow(factory) { NameLevel = level };
        await flow.SeedStudentsAsync(null, flow.Student("One"), flow.Student("Two"));
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync();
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
        (await open.Harness.AuditOfAsync("workflow.fan-out", open.TargetId)).Should().OnlyContain(a => a.ActorUserId == null);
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
        var flow = await FlowAsync();
        await flow.StoreTargetAsync(w => w.LastSavedBy = Guid.NewGuid());
        var parentEntry = await flow.ParentEntryAsync();

        var run = await flow.RunParentAsync(parentEntry, flow.Step());

        run.RunAsUserId.Should().BeNull();
        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        (await flow.Harness.AuditOfAsync("workflow.fan-out", flow.TargetId)).Should().OnlyContain(a => a.ActorUserId == null);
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
}
