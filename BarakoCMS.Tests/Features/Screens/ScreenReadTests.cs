using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.ScreenKit;

namespace BarakoCMS.Tests.Features.Screens;

/// <summary>
/// What a screen shows is checked again on every read, and a screen is a menu: it grants nothing the
/// endpoints behind it do not.
/// </summary>
[Collection("Integration1")]
public class ScreenReadTests(IntegrationTestFixture fixture)
{
    private readonly ScreenKit _kit = new(fixture);

    private static List<string> FieldNames(JsonElement screen) =>
        screen.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()!).ToList();

    private static List<string> ActionNames(JsonElement screen) =>
        screen.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("name").GetString()!).ToList();

    /// <summary>
    /// Loads and stores a document. A content type lives in its tenant, so it needs the tenant's session.
    /// A role is changed here and not through PUT /api/roles/{id}, so this evicts the cached permission
    /// decisions the way that endpoint does. Without it a decision cached by an earlier read keeps
    /// answering for five minutes, and the test proves the cache, not the rule.
    /// </summary>
    private async Task UpdateAsync<T>(Guid id, Action<T> change, string? tenant = null) where T : class
    {
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = tenant is null ? store.LightweightSession() : store.LightweightSession(tenant);
        var stored = await session.LoadAsync<T>(id, Ct);
        change(stored!);
        session.Store(stored!);
        await session.SaveChangesAsync(Ct);

        if (typeof(T) == typeof(Role))
        {
            using var scope = fixture.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<IPermissionResolver>().InvalidateAllPermissions();
        }
    }

    [Fact]
    public async Task A_field_the_role_can_no_longer_read_is_dropped_at_get_and_comes_back_when_it_can_again()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant, Field("Salary", SensitivityLevel.Sensitive));
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)], SystemCapabilities.ViewSensitive);
        var manager = await _kit.ManagerAsync(tenant);
        var clerk = await _kit.ClientAsync(tenant, role);
        var slug = Slug();
        (await SaveAsync(manager, Screen(slug, type.Name, ["Title", "Salary"], [role.Name]))).StatusCode.Should().Be(HttpStatusCode.OK);
        FieldNames(await BodyAsync(await clerk.GetAsync($"/api/screens/{slug}", Ct))).Should().Equal("Title", "Salary");

        await UpdateAsync<Role>(role.Id, r => r.SystemCapabilities = []);
        var lowered = await BodyAsync(await clerk.GetAsync($"/api/screens/{slug}", Ct));
        var inList = (await BodyAsync(await clerk.GetAsync("/api/screens", Ct))).GetProperty("items")[0];

        FieldNames(lowered).Should().Equal(["Title"], "the screen was saved when the role could read Salary, and it cannot now");
        FieldNames(inList).Should().Equal("Title");
        lowered.ToString().Should().NotContain("Salary");

        await UpdateAsync<Role>(role.Id, r => r.SystemCapabilities = [SystemCapabilities.ViewSensitive]);
        FieldNames(await BodyAsync(await clerk.GetAsync($"/api/screens/{slug}", Ct))).Should().Equal("Title", "Salary");
    }

    [Fact]
    public async Task A_field_made_sensitive_after_the_save_is_dropped_for_a_role_without_view_sensitive()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);
        var clerk = await _kit.ClientAsync(tenant, role);
        var slug = Slug();
        (await SaveAsync(manager, Screen(slug, type.Name, ["Title", "Notes"], [role.Name]))).StatusCode.Should().Be(HttpStatusCode.OK);
        FieldNames(await BodyAsync(await clerk.GetAsync($"/api/screens/{slug}", Ct))).Should().Equal("Title", "Notes");

        await UpdateAsync<ContentTypeDefinition>(type.Id, t => t.Fields.Single(f => f.Name == "Notes").Sensitivity = SensitivityLevel.Sensitive, tenant);

        FieldNames(await BodyAsync(await clerk.GetAsync($"/api/screens/{slug}", Ct))).Should().Equal("Title");
        var asManager = await BodyAsync(await manager.GetAsync("/api/screens?all=true", Ct));
        FieldNames(asManager.GetProperty("items")[0]).Should().Equal(["Title", "Notes"], "the manager's view is the screen as stored, so a round trip edit keeps the field");
    }

    [Fact]
    public async Task A_field_removed_from_the_type_or_a_transition_removed_from_the_lifecycle_disappears_from_the_answer()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        type.Lifecycle = new LifecycleDefinition
        {
            States = ["Draft", "Done"],
            InitialState = "Draft",
            Transitions = [new StateTransition { Name = "Finish", From = "Draft", To = "Done" }],
        };
        await _kit.StoreAsync(tenant, type);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);
        var clerk = await _kit.ClientAsync(tenant, role);
        var slug = Slug();
        (await SaveAsync(manager, Screen(slug, type.Name, ["Title", "Notes"], [role.Name], [Action("finish", "transition", "Finish")])))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var before = await BodyAsync(await clerk.GetAsync($"/api/screens/{slug}", Ct));
        FieldNames(before).Should().Equal("Title", "Notes");
        ActionNames(before).Should().Equal("finish");

        await UpdateAsync<ContentTypeDefinition>(type.Id, t =>
        {
            t.Fields.RemoveAll(f => f.Name == "Notes");
            t.Lifecycle!.Transitions.Clear();
        }, tenant);
        var after = await BodyAsync(await clerk.GetAsync($"/api/screens/{slug}", Ct));

        FieldNames(after).Should().Equal("Title");
        ActionNames(after).Should().BeEmpty();
    }

    [Fact]
    public async Task A_workflow_action_shows_only_to_a_caller_who_may_run_workflows_and_the_save_still_succeeds_without_it()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var flow = ScreenSaveRulesTests.Workflow(TestNames.Compact("wf"), type.Name);
        await _kit.StoreAsync(tenant, flow);
        var plain = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var runner = await _kit.RoleAsync(tenant, [Reads(type.Name)], SystemCapabilities.RunWorkflows);
        var manager = await _kit.ManagerAsync(tenant);
        var slug = Slug();

        var saved = await SaveAsync(manager, Screen(
            slug, type.Name, ["Title"], [plain.Name, runner.Name], [Action("run", "workflow", flow.Name)]));
        var withoutRight = await BodyAsync(await (await _kit.ClientAsync(tenant, plain)).GetAsync($"/api/screens/{slug}", Ct));
        var withRight = await BodyAsync(await (await _kit.ClientAsync(tenant, runner)).GetAsync($"/api/screens/{slug}", Ct));
        var asManager = (await BodyAsync(await manager.GetAsync("/api/screens?all=true", Ct))).GetProperty("items")[0];

        saved.StatusCode.Should().Be(HttpStatusCode.OK, "a role that cannot run workflows is not a reason to refuse the save");
        ActionNames(withoutRight).Should().BeEmpty();
        withoutRight.ToString().Should().NotContain(flow.Id.ToString(), "the id of a workflow the caller cannot run is not given away");
        ActionNames(withRight).Should().Equal("run");
        var action = withRight.GetProperty("actions")[0];
        action.GetProperty("method").GetString().Should().Be("POST");
        action.GetProperty("path").GetString().Should().Be($"/api/workflows/{flow.Id}/run");
        action.GetProperty("kind").GetString().Should().Be("workflow");
        ActionNames(asManager).Should().Equal("run");
    }

    [Fact]
    public async Task A_screen_grants_nothing_the_workflow_run_endpoint_does_not()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var flow = ScreenSaveRulesTests.Workflow(TestNames.Compact("wf"), type.Name);
        await _kit.StoreAsync(tenant, flow);
        var plain = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var runner = await _kit.RoleAsync(tenant, [Reads(type.Name)], SystemCapabilities.RunWorkflows);
        var manager = await _kit.ManagerAsync(tenant);
        (await SaveAsync(manager, Screen(Slug(), type.Name, ["Title"], [plain.Name, runner.Name], [Action("run", "workflow", flow.Name)])))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var refused = await (await _kit.ClientAsync(tenant, plain))
            .PostAsJsonAsync($"/api/workflows/{flow.Id}/run", new { entryId = Guid.NewGuid() }, Ct);
        var allowed = await (await _kit.ClientAsync(tenant, runner))
            .PostAsJsonAsync($"/api/workflows/{flow.Id}/run", new { entryId = Guid.NewGuid() }, Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        allowed.StatusCode.Should().NotBe(HttpStatusCode.Forbidden, "the control: the right to run workflows is what opens the route");
        allowed.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_role_on_a_screen_gets_no_entries_from_the_data_endpoint_it_has_no_read_rule_for()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        type.Lifecycle = new LifecycleDefinition
        {
            States = ["Draft", "Done"],
            InitialState = "Draft",
            Transitions = [new StateTransition { Name = "Finish", From = "Draft", To = "Done" }],
        };
        await _kit.StoreAsync(tenant, type);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);
        var clerk = await _kit.ClientAsync(tenant, role);
        var slug = Slug();
        (await SaveAsync(manager, Screen(slug, type.Name, ["Title"], [role.Name], [Action("finish", "transition", "Finish")])))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var before = await BodyAsync(await clerk.GetAsync($"/api/screens/{slug}", Ct));
        FieldNames(before).Should().Equal("Title");
        ActionNames(before).Should().Equal("finish");
        var entry = new Content
        {
            Id = Guid.NewGuid(),
            ContentType = type.Name,
            Status = ContentStatus.Published,
            Data = new Dictionary<string, object> { ["Title"] = "visible-marker" },
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        await _kit.StoreAsync(tenant, entry);
        var listed = await (await clerk.GetAsync($"/api/contents?contentType={type.Name}", Ct)).Content.ReadAsStringAsync(Ct);
        listed.Should().Contain(entry.Id.ToString(), "the control: with a Read rule the entry is readable");

        await UpdateAsync<Role>(role.Id, r => r.Permissions = []);

        var left = await clerk.GetAsync($"/api/screens/{slug}", Ct);
        left.StatusCode.Should().Be(HttpStatusCode.OK, "the screen is still the caller's, it lists the role");
        var leftBody = await BodyAsync(left);
        FieldNames(leftBody).Should().BeEmpty("a role with no Read rule on the type reads nothing there, and a role with no rule at all is not read as one that reads everything");
        ActionNames(leftBody).Should().BeEmpty();
        FieldNames((await BodyAsync(await clerk.GetAsync("/api/screens", Ct))).GetProperty("items")[0]).Should().BeEmpty();
        FieldNames((await BodyAsync(await manager.GetAsync("/api/screens?all=true", Ct))).GetProperty("items")[0]).Should().Equal(["Title"], "the manager's view is the screen as stored");
        var after = await clerk.GetAsync($"/api/contents?contentType={type.Name}", Ct);
        var text = await after.Content.ReadAsStringAsync(Ct);
        text.Should().NotContain(entry.Id.ToString());
        text.Should().NotContain("visible-marker");
    }
}
