using System.Security.Claims;
using System.Text.Json;
using BarakoCMS.Tests.Features.Connectors;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Saving a workflow with a ForEach step: the workflow it starts has to exist in the tenant, start
/// for an entry with no event of its own and have no ForEach itself, and the saver has to be allowed
/// to run workflows and to read what the query reads.
/// </summary>
[Collection("Integration2")]
public class ForEachSaveTests(IntegrationTestFixture factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WorkflowDefinition Parent(ForEachFlow flow, string? workflow = null, string? query = null, string name = "fe-parent-wf") => new()
    {
        Name = name + "-" + Guid.NewGuid().ToString("n")[..6], TriggerContentType = "enrollment", TriggerEvent = WorkflowEvents.Created,
        Actions = [new WorkflowAction
        {
            Type = "ForEach",
            Parameters = new() { ["Query"] = query ?? flow.QuerySlug, ["Workflow"] = workflow ?? flow.TargetName },
        }],
    };

    private async Task<ForEachFlow> FlowAsync(Action<WorkflowDefinition>? shape = null)
    {
        var flow = new ForEachFlow(factory);
        await flow.SeedStudentsAsync(null, flow.Student("One"));
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync(shape);
        return flow;
    }

    private async Task<List<string>> ErrorsAsync(WorkflowDefinition workflow)
    {
        using var scope = factory.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(workflow, Ct);
        return [.. result.Errors.Select(e => $"{e.Field}: {e.Message}")];
    }

    private async Task<List<string>> MissingAsync(Guid author, WorkflowDefinition workflow)
    {
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", author.ToString())], "test"));
        return await WorkflowSaveRights.MissingAsync(
            sp.GetRequiredService<IDocumentSession>(), sp.GetRequiredService<IPermissionResolver>(),
            sp.GetRequiredService<IWorkflowPluginRegistry>(), principal, workflow, Ct,
            sp.GetRequiredService<ISensitivityService>());
    }

    /// <summary>A user whose role may read the given fields of the students, and holds run_workflows when asked.</summary>
    private async Task<Guid> AuthorAsync(ForEachFlow flow, string[]? readable, bool mayRun)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = "fe" + Guid.NewGuid().ToString("n")[..10],
            SystemCapabilities = mayRun ? [SystemCapabilities.ManageWorkflows, SystemCapabilities.RunWorkflows] : [SystemCapabilities.ManageWorkflows],
            Permissions = [new ContentTypePermission
            {
                ContentTypeSlug = flow.Students,
                Read = new PermissionRule { Enabled = true, ReadableFields = readable?.ToList() },
            }],
        };
        var user = new User { Id = Guid.NewGuid(), Username = role.Name, Email = role.Name + "@example.com", RoleIds = [role.Id] };

        await using var session = flow.Store.LightweightSession();
        session.Store(role);
        session.Store(user);
        await session.SaveChangesAsync(Ct);
        return user.Id;
    }

    [Fact]
    public async Task A_sound_step_is_accepted()
    {
        var flow = await FlowAsync();

        (await ErrorsAsync(Parent(flow))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_target_with_its_own_for_each_is_refused_even_when_the_step_is_in_a_conditional_branch()
    {
        var branch = JsonSerializer.Serialize(new[] { new { Type = "ForEach", Parameters = new Dictionary<string, string> { ["Query"] = "any-query", ["Workflow"] = "any" } } });
        var flow = await FlowAsync(w => w.Actions =
        [
            new WorkflowAction { Type = "Conditional", Parameters = new() { ["Condition"] = "{{Name}} == a", ["ThenActions"] = branch } },
        ]);

        var errors = await ErrorsAsync(Parent(flow));

        errors.Should().ContainSingle().Which.Should().Contain("has a ForEach step").And.Contain("definitions stay flat");
    }

    [Fact]
    public async Task A_workflow_that_a_for_each_already_starts_cannot_be_saved_with_one()
    {
        var flow = await FlowAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(Parent(flow));
            await session.SaveChangesAsync(Ct);
        }

        var target = await flow.Harness.LoadWorkflowAsync(flow.TargetId);
        target!.Actions = [new WorkflowAction { Type = "ForEach", Parameters = new() { ["Query"] = flow.QuerySlug, ["Workflow"] = "someone-else" } }];

        (await ErrorsAsync(target)).Should().Contain(e => e.Contains("has a ForEach step that starts this workflow"));
    }

    [Fact]
    public async Task A_target_that_does_not_exist_is_refused()
    {
        var flow = await FlowAsync();

        (await ErrorsAsync(Parent(flow, workflow: "no-such-workflow"))).Should().ContainSingle()
            .Which.Should().Contain("No workflow named 'no-such-workflow' exists in this tenant");
    }

    [Fact]
    public async Task A_target_that_lives_in_another_tenant_is_refused()
    {
        var flow = await FlowAsync();
        var elsewhere = "fe-elsewhere-" + Guid.NewGuid().ToString("n")[..8];
        await using (var session = flow.Store.LightweightSession(QueryKit.Tenant()))
        {
            session.Store(new WorkflowDefinition
            {
                Id = Guid.NewGuid(), Name = elsewhere, TriggerContentType = flow.Students, TriggerContentTypes = [flow.Students],
                TriggerEvent = WorkflowEvents.Updated, TriggerEvents = [WorkflowEvents.Updated],
                Actions = [new WorkflowAction { Type = WorkflowStopHarness.Counting }],
            });
            await session.SaveChangesAsync(Ct);
        }

        (await ErrorsAsync(Parent(flow, workflow: elsewhere))).Should().ContainSingle().Which.Should().Contain("exists in this tenant");
    }

    [Fact]
    public async Task A_workflow_cannot_start_itself()
    {
        var flow = await FlowAsync();
        var parent = Parent(flow, workflow: flow.TargetName, name: "ignored");
        parent.Name = flow.TargetName;

        (await ErrorsAsync(parent)).Should().Contain(e => e.Contains("cannot start itself"));
    }

    [Fact]
    public async Task A_target_that_runs_on_a_clock_or_reads_the_transition_that_fires_it_is_refused()
    {
        var onClock = await FlowAsync(w =>
        {
            w.TriggerEvent = WorkflowEvents.Schedule;
            w.TriggerEvents = [WorkflowEvents.Schedule];
            w.Schedule = "0 0 * * *";
            w.Enabled = false;
        });
        var readsTransition = await FlowAsync(w => w.Actions =
            [new WorkflowAction { Type = WorkflowStopHarness.Counting, Parameters = new() { ["Note"] = "moved by {{transition.by.name}}" } }]);

        (await ErrorsAsync(Parent(onClock))).Should().ContainSingle().Which.Should().Contain("runs on a clock");
        (await ErrorsAsync(Parent(readsTransition))).Should().ContainSingle().Which.Should().Contain("reads the transition or schedule that fires it");
    }

    [Fact]
    public async Task A_target_that_does_not_run_on_the_type_the_query_finds_is_refused()
    {
        var flow = await FlowAsync(w =>
        {
            w.TriggerContentType = "some-other-type";
            w.TriggerContentTypes = ["some-other-type"];
        });

        (await ErrorsAsync(Parent(flow))).Should().ContainSingle().Which.Should().Contain("does not run on entries of type");
    }

    [Fact]
    public async Task A_for_each_inside_a_conditional_or_a_compensation_is_refused()
    {
        var flow = await FlowAsync();
        var branch = JsonSerializer.Serialize(new[] { new { Type = "ForEach", Parameters = new Dictionary<string, string> { ["Query"] = flow.QuerySlug, ["Workflow"] = flow.TargetName } } });
        var nested = Parent(flow);
        nested.Actions = [new WorkflowAction { Type = "Conditional", Parameters = new() { ["Condition"] = "{{Name}} == a", ["ThenActions"] = branch } }];
        var undone = Parent(flow);
        undone.Actions[0] = new WorkflowAction
        {
            Type = WorkflowStopHarness.Counting,
            Compensate = new WorkflowCompensation { Type = "ForEach", Parameters = new() { ["Query"] = flow.QuerySlug, ["Workflow"] = flow.TargetName } },
        };

        (await ErrorsAsync(nested)).Should().Contain(e => e.Contains("not part of a Conditional or a compensation"));
        (await ErrorsAsync(undone)).Should().Contain(e => e.Contains("not part of a Conditional or a compensation"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1001")]
    [InlineData("lots")]
    public async Task A_cap_out_of_range_is_refused(string cap)
    {
        var flow = await FlowAsync();
        var parent = Parent(flow);
        parent.Actions[0].Parameters["Cap"] = cap;

        (await ErrorsAsync(parent)).Should().ContainSingle().Which.Should().Contain("Cap must be a whole number from 1 to 1000");
    }

    [Theory]
    [InlineData(null, 1000)]
    [InlineData("", 1000)]
    [InlineData(" 25 ", 25)]
    [InlineData("1000", 1000)]
    public void A_missing_cap_is_the_default_and_a_number_in_range_is_taken(string? text, int expected)
    {
        var (cap, problem) = ForEachTargets.ReadCap(text);

        problem.Should().BeNull();
        cap.Should().Be(expected);
    }

    [Fact]
    public async Task A_saver_who_may_not_run_workflows_is_refused()
    {
        var flow = await FlowAsync();
        var cannotRun = await AuthorAsync(flow, readable: null, mayRun: false);
        var canRun = await AuthorAsync(flow, readable: null, mayRun: true);

        var refused = await MissingAsync(cannotRun, Parent(flow));
        var allowed = await MissingAsync(canRun, Parent(flow));

        refused.Should().ContainSingle().Which.Should().Contain("run_workflows").And.Contain("ForEach");
        allowed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_saver_who_may_not_read_a_field_the_query_selects_is_refused_by_name()
    {
        var flow = await FlowAsync();
        var narrow = await AuthorAsync(flow, readable: ["Fails"], mayRun: true);

        var missing = await MissingAsync(narrow, Parent(flow));

        missing.Should().ContainSingle().Which.Should().Contain(flow.QuerySlug).And.Contain("Name");
    }
}
