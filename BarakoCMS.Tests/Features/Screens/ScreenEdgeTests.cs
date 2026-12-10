using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.ScreenKit;

namespace BarakoCMS.Tests.Features.Screens;

/// <summary>Callers that are not a person, workflows that change after a save, the audit rows, and a caller who is not signed in.</summary>
[Collection("Integration1")]
public class ScreenEdgeTests(IntegrationTestFixture fixture)
{
    private readonly ScreenKit _kit = new(fixture);

    private static List<string> ActionNames(JsonElement screen) =>
        screen.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("name").GetString()!).ToList();

    private async Task ChangeWorkflowAsync(string tenant, Guid id, Action<WorkflowDefinition>? change)
    {
        await using var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession(tenant);
        if (change is null)
        {
            session.DeleteWhere<WorkflowDefinition>(w => w.Id == id);
        }
        else
        {
            var stored = await session.LoadAsync<WorkflowDefinition>(id, Ct);
            change(stored!);
            session.Store(stored!);
        }

        await session.SaveChangesAsync(Ct);
    }

    private sealed record Flow(string Tenant, ContentTypeDefinition Type, WorkflowDefinition Workflow, Role Runner, Role Plain, HttpClient Manager, string Slug);

    private async Task<Flow> SeedAsync()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var workflow = ScreenSaveRulesTests.Workflow(TestNames.Compact("wf"), type.Name);
        await _kit.StoreAsync(tenant, workflow);
        var runner = await _kit.RoleAsync(tenant, [Reads(type.Name)], SystemCapabilities.RunWorkflows);
        var plain = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);
        var slug = Slug();
        var saved = await SaveAsync(manager, Screen(slug, type.Name, ["Title"], [runner.Name, plain.Name], [Action("run", "workflow", workflow.Name)]));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        return new Flow(tenant, type, workflow, runner, plain, manager, slug);
    }

    [Fact]
    public async Task A_workflow_deleted_after_the_save_drops_its_action_and_a_disabled_one_drops_for_callers_only()
    {
        var f = await SeedAsync();
        var runner = await _kit.ClientAsync(f.Tenant, f.Runner);
        ActionNames(await BodyAsync(await runner.GetAsync($"/api/screens/{f.Slug}", Ct))).Should().Equal("run");

        await ChangeWorkflowAsync(f.Tenant, f.Workflow.Id, w => w.Enabled = false);
        ActionNames(await BodyAsync(await runner.GetAsync($"/api/screens/{f.Slug}", Ct))).Should().BeEmpty("a workflow that is switched off cannot be run");
        var asManager = (await BodyAsync(await f.Manager.GetAsync("/api/screens?all=true", Ct))).GetProperty("items")[0];
        ActionNames(asManager).Should().Equal(["run"], "the manager's view is the screen as stored");

        await ChangeWorkflowAsync(f.Tenant, f.Workflow.Id, w => w.Enabled = true);
        ActionNames(await BodyAsync(await runner.GetAsync($"/api/screens/{f.Slug}", Ct))).Should().Equal("run");

        await ChangeWorkflowAsync(f.Tenant, f.Workflow.Id, null);
        ActionNames(await BodyAsync(await runner.GetAsync($"/api/screens/{f.Slug}", Ct))).Should().BeEmpty("the workflow is gone");
    }

    [Fact]
    public async Task The_list_route_hides_a_workflow_action_without_run_workflows_as_the_get_route_does()
    {
        var f = await SeedAsync();

        var withRight = (await BodyAsync(await (await _kit.ClientAsync(f.Tenant, f.Runner)).GetAsync("/api/screens", Ct))).GetProperty("items")[0];
        var withoutBody = await (await _kit.ClientAsync(f.Tenant, f.Plain)).GetAsync("/api/screens", Ct);
        var without = (await BodyAsync(withoutBody)).GetProperty("items")[0];

        ActionNames(withRight).Should().Equal("run");
        ActionNames(without).Should().BeEmpty();
        (await withoutBody.Content.ReadAsStringAsync(Ct)).Should().NotContain(f.Workflow.Id.ToString());
    }

    [Fact]
    public async Task A_service_principal_cannot_save_or_replace_a_screen_and_may_delete_one()
    {
        var f = await SeedAsync();
        var managing = await _kit.ManagerRoleAsync(f.Tenant);
        var bot = await _kit.PrincipalAsync(f.Tenant, managing);
        var slug = Slug("bot");

        var created = await SaveAsync(bot, Screen(slug, f.Type.Name, ["Title"], [f.Plain.Name]));
        var replaced = await ReplaceAsync(bot, f.Slug, Screen(f.Slug, f.Type.Name, ["Title"], [f.Plain.Name]));
        var control = await SaveAsync(f.Manager, Screen(slug, f.Type.Name, ["Title"], [f.Plain.Name]));
        var deleted = await bot.DeleteAsync($"/api/screens/{slug}", Ct);

        created.StatusCode.Should().Be(HttpStatusCode.Forbidden, await created.Content.ReadAsStringAsync(Ct));
        replaced.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        control.StatusCode.Should().Be(HttpStatusCode.OK, "the same save by a person works");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent, "a delete judges no field, so it needs no stored user");
    }

    [Fact]
    public async Task A_caller_who_is_not_signed_in_gets_401_from_every_route()
    {
        var f = await SeedAsync();
        var anonymous = fixture.CreateClient();

        var statuses = new[]
        {
            (await anonymous.GetAsync("/api/screens", Ct)).StatusCode,
            (await anonymous.GetAsync($"/api/screens/{f.Slug}", Ct)).StatusCode,
            (await anonymous.PostAsJsonAsync("/api/screens", Screen(Slug(), f.Type.Name, ["Title"], [f.Plain.Name]), Ct)).StatusCode,
            (await anonymous.DeleteAsync($"/api/screens/{f.Slug}", Ct)).StatusCode,
        };

        statuses.Should().AllBeEquivalentTo(HttpStatusCode.Unauthorized);
        (await f.Manager.GetAsync($"/api/screens/{f.Slug}", Ct)).StatusCode.Should().NotBe(HttpStatusCode.Unauthorized, "the control");
    }

    [Fact]
    public async Task Create_update_and_delete_each_write_one_audit_row_naming_the_slug_and_the_caller()
    {
        var f = await SeedAsync();
        var slug = Slug("aud");

        (await SaveAsync(f.Manager, Screen(slug, f.Type.Name, ["Title"], [f.Plain.Name]))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReplaceAsync(f.Manager, slug, Screen(slug, f.Type.Name, ["Title", "Notes"], [f.Plain.Name]))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await f.Manager.DeleteAsync($"/api/screens/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await using var read = fixture.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var rows = (await read.Query<AuditEvent>().Where(e => e.TenantSlug == f.Tenant && e.TargetType == nameof(barakoCMS.Features.Screens.ScreenDefinition)).ToListAsync(Ct))
            .Where(e => e.Metadata is not null && e.Metadata["slug"].ToString() == slug)
            .ToList();

        rows.Select(r => r.Action).Should().BeEquivalentTo(["screen.created", "screen.updated", "screen.deleted"]);
        rows.Select(r => r.TargetId).Distinct().Should().ContainSingle();
        rows.Should().OnlyContain(r => r.ActorUserId != null);
    }
}
