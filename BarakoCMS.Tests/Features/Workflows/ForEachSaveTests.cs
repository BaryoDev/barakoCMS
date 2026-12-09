using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config;
using BarakoCMS.Tests.Features.Connectors;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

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

    private async Task<List<string>> MissingAsync(
        Guid author, WorkflowDefinition workflow, string? capabilityOf = null, string? capability = null, bool asServicePrincipal = false)
    {
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var claims = new List<Claim> { new("UserId", author.ToString()) };

        // A service principal key carries the principal's id as well, which is what tells it from a person.
        if (asServicePrincipal) claims.Add(new Claim(barakoCMS.Infrastructure.Auth.ApiKeyAuthenticationHandler.PrincipalClaim, Guid.NewGuid().ToString()));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        var registry = sp.GetRequiredService<IWorkflowPluginRegistry>();

        if (capabilityOf is not null)
        {
            // The core has no action that names a capability but ForEach, so one is made up.
            var real = registry;
            registry = Substitute.For<IWorkflowPluginRegistry>();
            registry.GetActionMetadata(Arg.Any<string>()).Returns(call => call.Arg<string>() == capabilityOf
                ? new WorkflowActionMetadata { Type = capabilityOf, RequiredCapability = capability! }
                : real.GetActionMetadata(call.Arg<string>()));
        }

        return await WorkflowSaveRights.MissingAsync(
            sp.GetRequiredService<IDocumentSession>(), sp.GetRequiredService<IPermissionResolver>(),
            registry, principal, workflow, Ct, sp.GetRequiredService<ISensitivityService>());
    }

    /// <summary>A user whose role may read the given fields of the students, and holds run_workflows when asked.</summary>
    private async Task<Guid> AuthorAsync(ForEachFlow flow, string[]? readable, bool mayRun, bool seesSensitive = false, params ContentTypePermission[] also)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = "fe" + Guid.NewGuid().ToString("n")[..10],
            SystemCapabilities = [SystemCapabilities.ManageWorkflows, .. mayRun ? [SystemCapabilities.RunWorkflows] : Array.Empty<string>(),
                .. seesSensitive ? [SystemCapabilities.ViewSensitive] : Array.Empty<string>()],
            Permissions = [new ContentTypePermission
            {
                ContentTypeSlug = flow.Students,
                Read = new PermissionRule { Enabled = true, ReadableFields = readable?.ToList() },
            }, .. also],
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

    /// <summary>
    /// A workflow on a clock runs as the person who saves it, so its ForEach is judged as that person:
    /// a saver who may read a Sensitive field saves it, and one who may not is refused, naming the
    /// field. Without a person behind the save (a service principal) the run has no identity and
    /// reads as a visitor, which a Sensitive field refuses.
    /// </summary>
    [Fact]
    public async Task A_workflow_on_a_clock_is_judged_as_the_saver_and_a_saver_without_the_right_is_refused()
    {
        var flow = new ForEachFlow(factory) { NameLevel = SensitivityLevel.Sensitive };
        await flow.SeedStudentsAsync(null, flow.Student("One"));
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync();
        var mayRead = await AuthorAsync(flow, readable: ["Name", "Fails"], mayRun: true, seesSensitive: true);
        var mayNot = await AuthorAsync(flow, readable: ["Fails"], mayRun: true, seesSensitive: false);
        var onClock = Parent(flow);
        onClock.TriggerEvent = WorkflowEvents.Schedule;
        onClock.TriggerEvents = [WorkflowEvents.Schedule];
        onClock.Schedule = "0 0 * * *";

        var allowed = await MissingAsync(mayRead, onClock);
        var refused = await MissingAsync(mayNot, onClock);

        allowed.Should().BeEmpty("the saver may read the field, and the run acts as the saver");
        refused.Should().NotBeEmpty().And.Contain(m => m.Contains(flow.QuerySlug) && m.Contains("Name"));
    }

    [Fact]
    public async Task A_workflow_on_a_clock_saved_with_no_person_behind_it_still_reads_as_a_visitor()
    {
        var flow = new ForEachFlow(factory) { NameLevel = SensitivityLevel.Sensitive };
        await flow.SeedStudentsAsync(null, flow.Student("One"));
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync();
        var saver = await AuthorAsync(flow, readable: ["Name", "Fails"], mayRun: true, seesSensitive: true);
        var onClock = Parent(flow);
        onClock.TriggerEvent = WorkflowEvents.Schedule;
        onClock.TriggerEvents = [WorkflowEvents.Schedule];
        onClock.Schedule = "0 0 * * *";

        var refused = await MissingAsync(saver, onClock, asServicePrincipal: true);

        refused.Should().ContainSingle().Which.Should().Contain("reads as a visitor").And.Contain(flow.QuerySlug).And.Contain("'Name'");
    }

    [Fact]
    public async Task A_query_step_of_a_workflow_on_a_clock_is_still_judged_as_the_saver()
    {
        var flow = new ForEachFlow(factory) { NameLevel = SensitivityLevel.Sensitive };
        await flow.SeedStudentsAsync(null, flow.Student("One"));
        await flow.SaveQueryAsync();
        var saver = await AuthorAsync(flow, readable: ["Name", "Fails"], mayRun: true, seesSensitive: true);
        var onClock = new WorkflowDefinition
        {
            Name = "fe-clock-query", TriggerContentType = "enrollment", TriggerEvent = WorkflowEvents.Schedule, Schedule = "0 0 * * *",
            Actions = [new WorkflowAction { Type = "Query", Parameters = new() { ["Query"] = flow.QuerySlug } }],
        };

        (await MissingAsync(saver, onClock)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_saver_who_could_not_create_what_the_targets_steps_create_is_refused()
    {
        var created = "ledger-" + Guid.NewGuid().ToString("n")[..6];
        var flow = await FlowAsync(w => w.Actions = [new WorkflowAction { Type = "CreateEntry", Parameters = new() { ["ContentType"] = created } }]);
        var cannot = await AuthorAsync(flow, readable: null, mayRun: true);
        var can = await AuthorAsync(flow, readable: null, mayRun: true, seesSensitive: false,
            new ContentTypePermission { ContentTypeSlug = created, Create = new PermissionRule { Enabled = true } });

        var refused = await MissingAsync(cannot, Parent(flow));
        var allowed = await MissingAsync(can, Parent(flow));

        refused.Should().ContainSingle().Which.Should().Contain(flow.TargetName).And.Contain($"You cannot create '{created}' entries");
        allowed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_saver_without_the_capability_a_target_step_names_is_refused()
    {
        var flow = await FlowAsync(w => w.Actions = [new WorkflowAction { Type = "NeedsCap" }]);
        var saver = await AuthorAsync(flow, readable: null, mayRun: true);

        var refused = await MissingAsync(saver, Parent(flow), capabilityOf: "NeedsCap", capability: "fe_special_capability");

        refused.Should().ContainSingle().Which.Should().Contain(flow.TargetName).And.Contain("'fe_special_capability' capability");
    }

    [Fact]
    public async Task A_parent_that_fires_on_the_type_its_target_writes_is_refused_and_one_that_does_not_is_not()
    {
        var writes = await FlowAsync(w => w.Actions = [new WorkflowAction { Type = "CreateEntry", Parameters = new() { ["ContentType"] = "enrollment" } }]);
        var elsewhere = await FlowAsync(w => w.Actions = [new WorkflowAction { Type = "CreateEntry", Parameters = new() { ["ContentType"] = "ledger-entry" } }]);
        var published = Parent(writes);
        published.TriggerEvent = WorkflowEvents.Published;

        (await ErrorsAsync(Parent(writes))).Should().ContainSingle().Which.Should().Contain("could start the next one").And.Contain("'enrollment'");
        (await ErrorsAsync(Parent(elsewhere))).Should().BeEmpty();
        (await ErrorsAsync(published)).Should().ContainSingle().Which.Should().Contain("could start the next one", "a status change fires Published");
    }

    [Fact]
    public async Task A_parent_on_a_transition_of_the_type_its_target_transitions_is_refused()
    {
        var flow = await FlowAsync(w => w.Actions =
            [new WorkflowAction { Type = "Transition", Parameters = new() { ["ContentType"] = "enrollment", ["Transition"] = "approve" } }]);
        var parent = Parent(flow);
        parent.TriggerEvent = WorkflowEvents.TransitionPrefix + "approve";

        (await ErrorsAsync(parent)).Should().Contain(e => e.Contains("could start the next one") && e.Contains("'enrollment'"));
    }

    [Fact]
    public async Task A_target_changed_so_a_parent_could_loop_or_could_no_longer_start_it_is_refused()
    {
        var flow = await FlowAsync();
        var parent = Parent(flow);
        using (var scope = factory.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(parent);
            await session.SaveChangesAsync(Ct);
        }

        var target = (await flow.Harness.LoadWorkflowAsync(flow.TargetId))!;
        var writing = Clone(target);
        writing.Actions = [new WorkflowAction { Type = "UpdateField", Parameters = new() { ["TargetId"] = "x", ["ContentType"] = "enrollment", ["Field"] = "data.A", ["Value"] = "1" } }];
        var onClock = Clone(target);
        onClock.TriggerEvent = WorkflowEvents.Schedule;
        onClock.TriggerEvents = [WorkflowEvents.Schedule];

        using var check = factory.Services.CreateScope();
        var read = check.ServiceProvider.GetRequiredService<IDocumentSession>();

        (await ForEachTargets.AsTargetAsync(read, writing, null, Ct)).Should().ContainSingle().Which.Message.Should().Contain("could start the next one");
        (await ForEachTargets.AsTargetAsync(read, onClock, null, Ct)).Should().ContainSingle().Which.Message.Should().Contain(parent.Name).And.Contain("runs on a clock");
        (await ForEachTargets.AsTargetAsync(read, target, null, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_workflow_a_for_each_starts_cannot_be_deleted_or_renamed_and_the_parents_are_named()
    {
        var flow = await FlowAsync();
        var parent = Parent(flow);
        using (var scope = factory.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(parent);
            await session.SaveChangesAsync(Ct);
        }

        var admin = await flow.Harness.AdminAsync();
        var delete = await admin.DeleteAsync($"/api/workflows/{flow.TargetId}", Ct);
        var rename = await admin.PutAsJsonAsync($"/api/workflows/{flow.TargetId}", new
        {
            name = flow.TargetName + "-renamed", triggerContentType = flow.Students, triggerContentTypes = new[] { flow.Students },
            triggerEvent = WorkflowEvents.Updated, triggerEvents = new[] { WorkflowEvents.Updated },
            actions = new[] { new { type = WorkflowStopHarness.Counting } },
        }, Ct);

        delete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await delete.Content.ReadAsStringAsync(Ct)).Should().Contain(parent.Name).And.Contain("deleted");
        rename.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await rename.Content.ReadAsStringAsync(Ct)).Should().Contain(parent.Name).And.Contain("renamed");
        (await flow.Harness.LoadWorkflowAsync(flow.TargetId))!.Name.Should().Be(flow.TargetName);

        var deleteParent = await admin.DeleteAsync($"/api/workflows/{parent.Id}", Ct);
        deleteParent.IsSuccessStatusCode.Should().BeTrue("a workflow that starts others, and that nothing starts, can be deleted");
    }

    private static WorkflowDefinition Clone(WorkflowDefinition w) =>
        JsonSerializer.Deserialize<WorkflowDefinition>(JsonSerializer.Serialize(w))!;

    private async Task<(string Tenant, HttpClient Client, string Type)> ConfigTenantAsync(ConfigCallers callers, string? type = null)
    {
        var tenant = await callers.TenantAsync();
        type ??= TestNames.Compact("delivery");
        await callers.StoreInTenantAsync(tenant, new ContentTypeDefinition
        {
            Id = Guid.NewGuid(), Name = type, DisplayName = type,
            Fields = [new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" }],
        });
        return (tenant, await callers.SuperAdminAsync(tenant), type);
    }

    private static object Pair(string type, string parent, string target, bool includeTarget = true)
    {
        var workflows = new Dictionary<string, object>
        {
            [parent] = new
            {
                triggerContentTypes = new[] { type },
                triggerEvents = new[] { WorkflowEvents.Created },
                actions = new[] { new { type = "ForEach", parameters = new Dictionary<string, string> { ["Query"] = "every-delivery", ["Workflow"] = target } } },
            },
        };
        if (includeTarget)
        {
            workflows[target] = new
            {
                triggerContentTypes = new[] { type },
                triggerEvents = new[] { WorkflowEvents.Updated },
                actions = new[] { new { type = "Webhook", parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/a" } } },
            };
        }

        return new { version = 1, workflows };
    }

    [Fact]
    public async Task A_document_holding_a_parent_and_its_target_plans_and_applies_into_an_empty_tenant()
    {
        var callers = new ConfigCallers(factory);
        var (tenant, client, type) = await ConfigTenantAsync(callers);
        var (parent, target) = (TestNames.Compact("parent-"), TestNames.Compact("target-"));

        var (planned, plan) = await ConfigCallers.PlanAsync(client, Pair(type, parent, target));
        var (applied, body) = await ConfigCallers.ApplyAsync(client, Pair(type, parent, target));

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        ConfigCallers.Changes(plan).Should().Contain($"workflows/{parent} create").And.Contain($"workflows/{target} create");
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var stored = await callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().ToListAsync(Ct));
        stored!.Select(w => w.Name).Should().BeEquivalentTo([parent, target]);
        stored.Single(w => w.Name == parent).Actions.Single().Type.Should().Be("ForEach");
    }

    [Fact]
    public async Task An_export_of_a_valid_pair_applies_to_another_empty_tenant()
    {
        var callers = new ConfigCallers(factory);
        var (_, source, type) = await ConfigTenantAsync(callers);
        var (parent, target) = (TestNames.Compact("parent-"), TestNames.Compact("target-"));
        (await ConfigCallers.ApplyAsync(source, Pair(type, parent, target))).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var (_, export) = await ConfigCallers.ExportAsync(source, "workflows");

        var (empty, client, _) = await ConfigTenantAsync(callers, type);
        var (applied, body) = await ConfigCallers.ApplyAsync(client, new { version = 1, workflows = export.GetProperty("workflows") });

        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await callers.InTenantAsync(empty, s => s.Query<WorkflowDefinition>().CountAsync(Ct))).Should().Be(2);
    }

    [Fact]
    public async Task A_document_that_leaves_out_the_target_of_its_parent_is_refused()
    {
        var callers = new ConfigCallers(factory);
        var (tenant, client, type) = await ConfigTenantAsync(callers);
        var (parent, target) = (TestNames.Compact("parent-"), TestNames.Compact("target-"));

        var (applied, body) = await ConfigCallers.ApplyAsync(client, Pair(type, parent, target, includeTarget: false));

        applied.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.ToString().Should().Contain($"No workflow named '{target}'");
        (await callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().CountAsync(Ct))).Should().Be(0);
    }
}
