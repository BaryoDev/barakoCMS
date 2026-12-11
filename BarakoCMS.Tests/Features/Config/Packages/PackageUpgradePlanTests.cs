using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// A plan of another version of the installed package answers an <c>upgrade</c> block: a three way view
/// of the file the tenant installed, the file in the request and what the tenant holds now (#1204).
/// Each test is one row of the algorithm table. Nothing here is written.
/// </summary>
[Collection("Integration1")]
public class PackageUpgradePlanTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageUpgradePlanTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
    }

    private async Task<(string Tenant, HttpClient Client)> NewTenantAsync()
    {
        var tenant = await _callers.TenantAsync();
        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    /// <summary>A content type of the tenant for a workflow to watch. It is not part of any package.</summary>
    private async Task<string> WatchedTypeAsync(string tenant)
    {
        var type = TestNames.Compact("watched");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        return type;
    }

    private static async Task InstallAsync(HttpClient client, object document)
    {
        var (response, body) = await PlanThenInstallAsync(client, document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
    }

    private static async Task<JsonElement> PlanOkAsync(HttpClient client, object document)
    {
        var (response, body) = await PackagePlanAsync(client, document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("package").GetProperty("state").GetString().Should().Be("other-version");
        return body;
    }

    private static List<string> ChangesOf(JsonElement body) => Changes(body.GetProperty("plan"));

    private async Task CreateWorkflowAsync(HttpClient client, string name, string type, string url)
    {
        var created = await client.PostAsJsonAsync("/api/workflows", new
        {
            name,
            triggerContentType = type,
            triggerEvent = "Created",
            actions = new[] { new { type = "Webhook", parameters = new Dictionary<string, string> { ["Url"] = url } } },
        }, Ct);
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_document_the_package_changes_and_the_tenant_did_not_edit_is_planned_as_changed()
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var installed = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, installed);

        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }));

        ItemsOf(body).Should().NotBeEmpty();
        var item = ItemFor(body, "roles", role)!.Value;
        item.GetProperty("change").GetString().Should().Be("changed");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeFalse();
        Outcome(item).Should().Be("changed");
        item.GetProperty("needsResolution").GetBoolean().Should().BeFalse();
        item.GetProperty("summary").GetString().Should().NotBeNullOrEmpty();
        ChangesOf(body).Should().Contain($"roles/{role} change");
        body.GetProperty("plan").GetProperty("applied").GetBoolean().Should().BeFalse();

        var upgrade = UpgradeOf(body);
        upgrade.GetProperty("fromVersion").GetString().Should().Be("1.0.0");
        upgrade.GetProperty("toVersion").GetString().Should().Be("1.1.0");
        upgrade.GetProperty("fromHash").GetString().Should().Be(HashOf(installed));
        upgrade.GetProperty("direction").GetString().Should().Be("upgrade");
        upgrade.GetProperty("baseline").GetString().Should().Be("recorded");
        upgrade.GetProperty("token").GetString().Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public async Task A_document_the_package_changes_and_the_tenant_edited_needs_a_resolution_and_is_not_overwritten()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var added = TestNames.Compact("Added ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        await EditRoleAsync(_callers, tenant, role, r => r.Description = "edited here");

        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("second"), [added] = RoleDoc("new") }));

        ItemsOf(body).Should().NotBeEmpty();
        var item = ItemFor(body, "roles", role)!.Value;
        item.GetProperty("change").GetString().Should().Be("changed");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeTrue();
        Outcome(item).Should().Be("needs-resolution");
        item.GetProperty("needsResolution").GetBoolean().Should().BeTrue();
        item.GetProperty("summary").GetString().Should().Contain($"Replacing it would change role '{role}'", "the admin decides on what the new file does");
        Details(item).Should().Contain("description changes", "what choosing the new file's version does to the tenant's role");
        Details(item).Should().Contain(d => d.StartsWith("Changed here since 1.0.0:"));
        ChangesOf(body).Should().Equal([$"roles/{added} create"], "the plan does not pick overwrite for the admin");
        (await _callers.InTenantAsync(null, s => s.Query<Role>().SingleAsync(r => r.Name == role && r.TenantSlug == tenant, Ct)))!
            .Description.Should().Be("edited here");
    }

    [Fact]
    public async Task A_document_the_package_changes_and_the_tenant_already_holds_as_the_new_file_has_it_needs_no_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var added = TestNames.Compact("Added ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        await EditRoleAsync(_callers, tenant, role, r => r.Description = "second");

        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("second"), [added] = RoleDoc("new") }));

        ItemsOf(body).Should().ContainSingle("the control: the added document is listed").Which.GetProperty("key").GetString().Should().Be(added);
        ItemFor(body, "roles", role).Should().BeNull("the tenant edited it to what the package now says, so there is nothing to decide");
        ChangesOf(body).Should().Equal($"roles/{added} create");
    }

    [Fact]
    public async Task A_document_the_new_file_writes_a_default_the_old_file_left_out_is_not_an_item_and_is_counted_as_kept()
    {
        var (_, client) = await NewTenantAsync();
        var same = TestNames.Compact("Same ");
        var changed = TestNames.Compact("Changed ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [same] = RoleDoc("first"), [changed] = RoleDoc("first") }));

        // The flag the new file writes is the one the tenant's role holds, and a plan of it changes nothing.
        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new()
        {
            [same] = new { description = "first", systemCapabilities = new[] { "view_audit_log" }, requireMfa = false, invitable = false },
            [changed] = RoleDoc("second"),
        }));

        ItemsOf(body).Should().ContainSingle("the control: the role that changes is listed").Which.GetProperty("key").GetString().Should().Be(changed);
        ItemFor(body, "roles", same).Should().BeNull("the file differs in text and the engine finds nothing to change, so there is nothing to decide");
        ChangesOf(body).Should().Equal([$"roles/{changed} change"]);
        KeptIn(body, "roles").Should().Be(1, "the role with no item is counted as kept");
    }

    [Fact]
    public async Task A_document_the_package_adds_is_planned_as_created()
    {
        var (_, client) = await NewTenantAsync();
        var kept = TestNames.Compact("Desk ");
        var added = TestNames.Compact("Added ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [kept] = RoleDoc("first") }));

        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [kept] = RoleDoc("first"), [added] = RoleDoc("new") }));

        ItemsOf(body).Should().ContainSingle("only the added document changes anything");
        var item = ItemFor(body, "roles", added)!.Value;
        item.GetProperty("change").GetString().Should().Be("added");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeFalse();
        Outcome(item).Should().Be("created");
        ChangesOf(body).Should().Contain($"roles/{added} create");
    }

    [Fact]
    public async Task A_document_the_package_adds_and_the_tenant_already_holds_differently_needs_a_resolution()
    {
        var (tenant, client) = await NewTenantAsync();
        var kept = TestNames.Compact("Desk ");
        var held = TestNames.Compact("Held ");
        var added = TestNames.Compact("Added ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [kept] = RoleDoc("first") }));
        await _callers.StoreInTenantAsync(null, new Role
        {
            Id = Guid.NewGuid(), Name = held, TenantSlug = tenant, Description = "mine", SystemCapabilities = ["view_audit_log"],
        });

        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [kept] = RoleDoc("first"), [held] = RoleDoc("theirs"), [added] = RoleDoc("new") }));

        ItemsOf(body).Should().HaveCount(2);
        var item = ItemFor(body, "roles", held)!.Value;
        item.GetProperty("change").GetString().Should().Be("added");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeTrue("the tenant holds the key already, so it is treated as edited");
        Outcome(item).Should().Be("needs-resolution");
        item.GetProperty("summary").GetString().Should().Contain($"Replacing it would change role '{held}'");
        Details(item).Should().Contain("description changes", "an added key the tenant holds says what taking the file's version does to it");
        ChangesOf(body).Should().Equal([$"roles/{added} create"], "the plan does not replace what the tenant holds");
    }

    [Fact]
    public async Task A_document_the_package_adds_and_the_tenant_already_holds_the_same_needs_no_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var kept = TestNames.Compact("Desk ");
        var held = TestNames.Compact("Held ");
        var added = TestNames.Compact("Added ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [kept] = RoleDoc("first") }));
        await _callers.StoreInTenantAsync(null, new Role
        {
            Id = Guid.NewGuid(), Name = held, TenantSlug = tenant, Description = "same", SystemCapabilities = ["view_audit_log"],
        });

        var body = await PlanOkAsync(client, Pack("1.1.0",
            roles: new() { [kept] = RoleDoc("first"), [held] = RoleDoc("same"), [added] = RoleDoc("new") }));

        ItemsOf(body).Should().ContainSingle("the control: the document that is not held is listed").Which
            .GetProperty("key").GetString().Should().Be(added);
        ItemFor(body, "roles", held).Should().BeNull("the tenant holds it as the package has it, so there is nothing to decide");
        ChangesOf(body).Should().NotContain(c => c.StartsWith($"roles/{held} "));
    }

    [Fact]
    public async Task A_document_the_package_leaves_as_it_was_stays_as_the_tenant_holds_it_in_a_section_that_only_adds_and_changes()
    {
        var (tenant, client) = await NewTenantAsync();
        var same = TestNames.Compact("Same ");
        var added = TestNames.Compact("Added ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [same] = RoleDoc("first") }));
        await EditRoleAsync(_callers, tenant, same, r => r.Description = "edited here");

        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [same] = RoleDoc("first"), [added] = RoleDoc("new") }));

        ChangesOf(body).Should().Contain($"roles/{added} create", "the control: the plan holds the added role");
        ChangesOf(body).Should().NotContain(c => c.StartsWith($"roles/{same} "), "the package does not change it, so the plan does not put it back");
        ItemFor(body, "roles", same).Should().BeNull();
        KeptIn(body, "roles").Should().Be(1, "the edited role the package does not change");
    }

    [Fact]
    public async Task A_document_the_package_leaves_as_it_was_stays_as_the_tenant_holds_it_in_a_section_that_converges()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(tenant);
        var same = TestNames.Compact("same-");
        var added = TestNames.Compact("added-");
        await InstallAsync(client, Pack("1.0.0", workflows: new() { [same] = WorkflowDoc(type, "https://hooks.example.com/same") }));
        await EditWorkflowAsync(_callers, tenant, same, w => w.Enabled = false);

        var body = await PlanOkAsync(client, Pack("1.1.0", workflows: new()
        {
            [same] = WorkflowDoc(type, "https://hooks.example.com/same"),
            [added] = WorkflowDoc(type, "https://hooks.example.com/added"),
        }));

        ChangesOf(body).Should().Contain($"workflows/{added} create", "the control: the plan holds the added workflow");
        ChangesOf(body).Should().NotContain(c => c.StartsWith($"workflows/{same} "),
            "the section deletes what its document leaves out and sets what it holds, and the package changes neither");
        body.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeFalse();
        ItemFor(body, "workflows", same).Should().BeNull();
        KeptIn(body, "workflows").Should().Be(1);
    }

    [Fact]
    public async Task A_document_the_package_drops_is_orphaned_in_a_section_that_never_removes_and_stays()
    {
        var (tenant, client) = await NewTenantAsync();
        var plain = TestNames.Compact("Plain ");
        var edited = TestNames.Compact("Edited ");
        var added = TestNames.Compact("Added ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [plain] = RoleDoc("first"), [edited] = RoleDoc("first") }));
        await EditRoleAsync(_callers, tenant, edited, r => r.Description = "edited here");

        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [added] = RoleDoc("new") }));

        ItemsOf(body).Should().HaveCount(3);
        var dropped = ItemFor(body, "roles", plain)!.Value;
        Outcome(dropped).Should().Be("orphaned");
        dropped.GetProperty("change").GetString().Should().Be("removed");
        dropped.GetProperty("changedSinceInstall").GetBoolean().Should().BeFalse();
        var droppedEdited = ItemFor(body, "roles", edited)!.Value;
        Outcome(droppedEdited).Should().Be("orphaned", "no choice removes a role, so there is nothing to decide");
        droppedEdited.GetProperty("changedSinceInstall").GetBoolean().Should().BeTrue();
        ChangesOf(body).Should().Contain($"roles/{added} create");
        ChangesOf(body).Should().NotContain(c => c.StartsWith($"roles/{plain} ") || c.StartsWith($"roles/{edited} "));
        (await _callers.InTenantAsync(null, s => s.Query<Role>().CountAsync(r => r.TenantSlug == tenant && (r.Name == plain || r.Name == edited), Ct)))
            .Should().Be(2, "the plan removes nothing");
    }

    [Fact]
    public async Task A_workflow_the_package_drops_and_the_tenant_did_not_edit_is_planned_as_removed_and_destructive()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(tenant);
        var dropped = TestNames.Compact("dropped-");
        var same = TestNames.Compact("same-");
        await InstallAsync(client, Pack("1.0.0", workflows: new()
        {
            [dropped] = WorkflowDoc(type, "https://hooks.example.com/dropped"),
            [same] = WorkflowDoc(type, "https://hooks.example.com/same"),
        }));

        var body = await PlanOkAsync(client, Pack("1.1.0", workflows: new() { [same] = WorkflowDoc(type, "https://hooks.example.com/same") }));

        ItemsOf(body).Should().ContainSingle();
        var item = ItemFor(body, "workflows", dropped)!.Value;
        Outcome(item).Should().Be("removed");
        item.GetProperty("change").GetString().Should().Be("removed");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeFalse();
        ChangesOf(body).Should().Equal($"workflows/{dropped} destructive");
        body.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeTrue();
        (await _callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().AnyAsync(w => w.Name == dropped, Ct)))
            .Should().BeTrue("a plan removes nothing");
    }

    [Fact]
    public async Task A_workflow_the_package_drops_and_the_tenant_edited_needs_a_resolution_and_one_the_tenant_removed_needs_none()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(tenant);
        var edited = TestNames.Compact("edited-");
        var gone = TestNames.Compact("gone-");
        var added = TestNames.Compact("added-");
        await InstallAsync(client, Pack("1.0.0", workflows: new()
        {
            [edited] = WorkflowDoc(type, "https://hooks.example.com/edited"),
            [gone] = WorkflowDoc(type, "https://hooks.example.com/gone"),
        }));
        await EditWorkflowAsync(_callers, tenant, edited, w => w.Enabled = false);
        var goneId = (await _callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().SingleAsync(w => w.Name == gone, Ct)))!.Id;
        await DeleteAsync<WorkflowDefinition>(_fixture, tenant, goneId);

        var body = await PlanOkAsync(client, Pack("1.1.0", workflows: new() { [added] = WorkflowDoc(type, "https://hooks.example.com/added") }));

        ItemsOf(body).Should().HaveCount(2, "the edited one needs a decision, the added one is created, and the one the tenant removed is neither");
        var item = ItemFor(body, "workflows", edited)!.Value;
        Outcome(item).Should().Be("needs-resolution");
        item.GetProperty("change").GetString().Should().Be("removed");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeTrue();
        ItemFor(body, "workflows", gone).Should().BeNull("the tenant removed it already, so there is nothing to remove");
        ChangesOf(body).Should().Equal($"workflows/{added} create");
        (await _callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().AnyAsync(w => w.Name == edited, Ct))).Should().BeTrue();
    }

    [Fact]
    public async Task A_workflow_the_tenant_made_is_kept_and_counted_and_never_planned_for_removal()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(tenant);
        var packaged = TestNames.Compact("packaged-");
        var mine = TestNames.Compact("mine-");
        await InstallAsync(client, Pack("1.0.0", workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/one") }));
        await CreateWorkflowAsync(client, mine, type, "https://hooks.example.com/mine");

        var body = await PlanOkAsync(client, Pack("1.1.0", workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/two") }));

        ChangesOf(body).Should().Equal($"workflows/{packaged} change");
        body.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeFalse("the section would delete a workflow its document leaves out");
        ItemFor(body, "workflows", mine).Should().BeNull();
        KeptIn(body, "workflows").Should().Be(1, "the tenant's own workflow is counted and not listed");
    }

    [Fact]
    public async Task A_document_written_without_its_defaults_does_not_look_edited()
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var installed = Pack("1.0.0", roles: new() { [role] = new { systemCapabilities = new[] { "view_audit_log" } } });
        await InstallAsync(client, installed);

        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("now it has one") }));

        ItemsOf(body).Should().ContainSingle();
        var item = ItemFor(body, "roles", role)!.Value;
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeFalse("what the tenant holds is what a plan of the installed file makes of it, defaults and all");
        Outcome(item).Should().Be("changed");
    }

    [Fact]
    public async Task An_edited_content_type_keeps_its_added_field_in_the_plan_and_names_what_a_replacement_would_lose()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        object TypeDoc(string display) => new { displayName = display, fields = new[] { new { name = "Title", displayName = "Title", type = "string" } } };
        await InstallAsync(client, Manifest("typed-pack", "1.0.0", null, ("contentTypes", new Dictionary<string, object> { [type] = TypeDoc("Post") })));
        var definition = (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == type, Ct)))!;
        definition.Fields.Add(new FieldDefinition { Name = "Notes", DisplayName = "Notes", Type = "string" });
        await _callers.StoreInTenantAsync(tenant, definition);

        var body = await PlanOkAsync(client, Manifest("typed-pack", "1.1.0", null, ("contentTypes", new Dictionary<string, object> { [type] = TypeDoc("Post v2") })));

        ItemsOf(body).Should().ContainSingle();
        var item = ItemFor(body, "contentTypes", type)!.Value;
        Outcome(item).Should().Be("needs-resolution");
        Details(item).Should().Contain(d => d.Contains("Notes"), "the edit is named");
        body.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeFalse("the plan keeps the tenant's version, so it removes nothing");
        ChangesOf(body).Should().BeEmpty();
        (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == type, Ct)))!
            .Fields.Select(f => f.Name).Should().Contain("Notes");
    }

    [Fact]
    public async Task A_section_that_cannot_be_compared_with_the_installed_file_treats_each_document_in_it_as_changed()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        var gone = TestNames.Compact("Gone");
        var left = TestNames.Compact("Left");
        await _callers.StoreInTenantAsync(null,
            new Role { Id = Guid.NewGuid(), Name = gone, TenantSlug = tenant, SystemCapabilities = ["view_audit_log"] },
            new Role { Id = Guid.NewGuid(), Name = left, TenantSlug = tenant, SystemCapabilities = ["view_audit_log"] });
        object Rule(bool create) => new { read = new { enabled = true }, create = new { enabled = create } };
        object Rules(bool create) => new Dictionary<string, object> { [$"{gone}/{type}"] = Rule(false), [$"{left}/{type}"] = Rule(create) };
        await InstallAsync(client, Manifest("rules-pack", "1.0.0", null, ("permissionRules", Rules(false))));
        var goneRole = (await _callers.InTenantAsync(null, s => s.Query<Role>().SingleAsync(r => r.Name == gone && r.TenantSlug == tenant, Ct)))!;
        await DeleteAsync<Role>(_fixture, null, goneRole.Id);

        var body = await PlanOkAsync(client, Manifest("rules-pack", "1.1.0", null, ("permissionRules", Rules(true))));

        ItemsOf(body).Should().NotBeEmpty();
        var item = ItemFor(body, "permissionRules", $"{left}/{type}")!.Value;
        Outcome(item).Should().Be("needs-resolution", "the installed file's rules could not be planned, so no rule can be told unchanged");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeTrue();
        NotesOf(body).Should().Contain(n => n.Contains("'permissionRules' could not be compared"));
    }

    [Fact]
    public async Task Two_workflows_stored_under_one_name_are_a_section_error_naming_it_and_every_workflow_change_needs_a_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(tenant);
        var packaged = TestNames.Compact("packaged-");
        var twin = TestNames.Compact("twin-");
        await InstallAsync(client, Pack("1.0.0", workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/one") }));
        // Two workflows under one name cannot be told apart, so the section cannot hand either back to a plan.
        await _callers.StoreInTenantAsync(tenant,
            new WorkflowDefinition { Id = Guid.NewGuid(), Name = twin, TriggerContentType = type, TriggerContentTypes = [type], TriggerEvents = ["Created"] },
            new WorkflowDefinition { Id = Guid.NewGuid(), Name = twin, TriggerContentType = type, TriggerContentTypes = [type], TriggerEvents = ["Created"] });

        var body = await PlanOkAsync(client, Pack("1.1.0", workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/two") }));

        var errors = body.GetProperty("plan").GetProperty("sections").EnumerateArray()
            .Single(s => s.GetProperty("section").GetString() == "workflows").GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).ToList();
        errors.Should().ContainSingle().Which.Should().Contain($"'{twin}': 2 workflows are stored under this name");
        ChangesOf(body).Should().BeEmpty("a section with an error plans nothing for the workflows");
        ItemFor(body, "workflows", twin).Should().BeNull("neither file names it");
        Outcome(ItemFor(body, "workflows", packaged)!.Value).Should().Be("needs-resolution", "the installed file could not be compared with the tenant's workflows");
        Details(ItemFor(body, "workflows", packaged)!.Value).Should().ContainSingle()
            .Which.Should().StartWith("What replacing it would do could not be read", "the item changes a workflow, so it says nothing of removing one");
        NotesOf(body).Should().Contain(n => n.Contains("'workflows' could not be compared with the installed file"));
        NotesOf(body).Should().Contain(n => n.Contains("'workflows' could not be compared with the new file"));
    }

    [Fact]
    public async Task An_edited_item_in_a_section_the_new_file_cannot_be_planned_for_says_its_effect_was_not_read_and_a_note_names_the_section()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(tenant);
        var packaged = TestNames.Compact("packaged-");
        var broken = TestNames.Compact("broken-");
        await InstallAsync(client, Pack("1.0.0", workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/one") }));
        await EditWorkflowAsync(_callers, tenant, packaged, w => w.Actions[0].Parameters["Url"] = "https://hooks.example.com/mine");
        // A workflow with no action is refused wherever a workflow is checked, so the new file cannot be planned for the section.
        var brokenDoc = new { triggerContentTypes = new[] { type }, triggerEvents = new[] { "Created" }, actions = Array.Empty<object>() };

        var body = await PlanOkAsync(client, Pack("1.1.0", workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/two"), [broken] = brokenDoc }));

        var item = ItemFor(body, "workflows", packaged)!.Value;
        Outcome(item).Should().Be("needs-resolution");
        item.GetProperty("change").GetString().Should().Be("changed");
        item.GetProperty("summary").GetString().Should().NotContain("Replacing it would");
        Details(item).Should().Equal(
            "What replacing it would do could not be read, because the new file could not be planned against this tenant's 'workflows' section.",
            "Changed here since 1.0.0: this tenant's copy no longer matches what 1.0.0 installed.");
        NotesOf(body).Should().Contain(n => n.StartsWith("'workflows' could not be compared with the new file") && n.Contains("At least one action is required"));
        NotesOf(body).Should().NotContain(n => n.Contains("could not be compared with the installed file"), "the control: the installed file was planned, so the edit is known");
    }

    [Fact]
    public async Task A_workflow_the_tenant_made_that_todays_rules_refuse_is_a_section_error_naming_it_and_nothing_else_is_blocked()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(tenant);
        var packaged = TestNames.Compact("packaged-");
        var role = TestNames.Compact("Desk ");
        var mine = TestNames.Compact("mine-");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }, workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/one") }));
        // A label with a format character outside the basic plane was accepted before 6.0 and is refused wherever a workflow is checked now.
        await _callers.StoreInTenantAsync(tenant, new WorkflowDefinition
        {
            Id = Guid.NewGuid(), Name = mine, TriggerContentType = type, TriggerContentTypes = [type], TriggerEvents = ["Created"],
            Actions = [new WorkflowAction { Type = "Webhook", Label = "Notify \U000E0041", Parameters = new() { ["Url"] = "https://hooks.example.com/mine" } }],
        });

        var body = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }, workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/two") }));

        var workflows = body.GetProperty("plan").GetProperty("sections").EnumerateArray().Single(s => s.GetProperty("section").GetString() == "workflows");
        workflows.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).Should().ContainSingle().Which.Should().Contain($"'{mine}'");
        ChangesOf(body).Should().Contain($"roles/{role} change", "a section with an error does not block the others");
        Outcome(ItemFor(body, "roles", role)!.Value).Should().Be("changed");
    }

    [Fact]
    public async Task A_workflow_the_upgrade_changes_is_said_to_be_saved_as_the_person_who_applies_it()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(tenant);
        var packaged = TestNames.Compact("packaged-");
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }, workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/one") }));

        var withWorkflow = await PlanOkAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("first") }, workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/two") }));
        var unchanged = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }, workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/one") });
        ((Dictionary<string, object>)unchanged["package"])["description"] = "A note to hold the list open";
        var withoutWorkflow = await PlanOkAsync(client, unchanged);

        ChangesOf(withWorkflow).Should().Contain($"workflows/{packaged} change");
        NotesOf(withWorkflow).Should().Contain(n => n.Contains("saved as the person who applies it"));
        ChangesOf(withoutWorkflow).Should().NotContain(c => c.StartsWith("workflows/"));
        NotesOf(withoutWorkflow).Should().Contain(n => n.StartsWith("The description is not the same"), "the control: the notes are not empty");
        NotesOf(withoutWorkflow).Should().NotContain(n => n.Contains("saved as the person who applies it"), "no workflow changes, so nothing is re-saved");
    }

    [Fact]
    public async Task A_title_that_differs_and_a_section_the_new_file_leaves_out_are_said_in_notes()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(tenant);
        var role = TestNames.Compact("Desk ");
        var installed = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }, workflows: new() { [TestNames.Compact("w-")] = WorkflowDoc(type, "https://hooks.example.com/one") });
        ((Dictionary<string, object>)installed["package"])["title"] = "Blog starter";
        await InstallAsync(client, installed);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        ((Dictionary<string, object>)next["package"])["title"] = "Something else";

        var body = await PlanOkAsync(client, next);

        var notes = NotesOf(body);
        notes.Should().NotBeEmpty();
        notes.Should().Contain(n => n.Contains("'Blog starter'") && n.Contains("'Something else'"));
        notes.Should().Contain(n => n.StartsWith("'workflows' is in 1.0.0 and not in 1.1.0"));
        ChangesOf(body).Should().NotContain(c => c.StartsWith("workflows/"), "a section the new file leaves out is not touched");
    }

    [Fact]
    public async Task A_plan_for_a_state_other_than_another_version_is_answered_as_it_was_and_holds_no_upgrade_block()
    {
        var (_, client) = await NewTenantAsync();
        var (fresh, _, _) = Sample(name: "alpha-pack");
        await AssertAnsweredAsBeforeAsync(client, fresh, "none");

        var (installed, _, _) = Sample(name: "alpha-pack");
        await InstallAsync(client, installed);
        await AssertAnsweredAsBeforeAsync(client, installed, "same");
        var (otherContent, _, _) = Sample(name: "alpha-pack");
        await AssertAnsweredAsBeforeAsync(client, otherContent, "other-content");
        var (otherPackage, _, _) = Sample(name: "beta-pack");
        await AssertAnsweredAsBeforeAsync(client, otherPackage, "other-package");
    }

    /// <summary>
    /// The answer holds <c>package</c> and <c>plan</c> and nothing else, and its plan is the one a plain
    /// <c>POST /api/config/plan</c> gives the same sections.
    /// </summary>
    private static async Task AssertAnsweredAsBeforeAsync(HttpClient client, Dictionary<string, object> document, string state)
    {
        var (response, body) = await PackagePlanAsync(client, document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("package").GetProperty("state").GetString().Should().Be(state);
        body.EnumerateObject().Select(p => p.Name).Should().Equal("package", "plan");
        body.ToString().Should().NotContain("\"upgrade\"");

        var bare = document.Where(p => p.Key != "package").ToDictionary(p => p.Key, p => p.Value);
        var (_, plain) = await ConfigCallers.PlanAsync(client, bare);
        JsonElement.DeepEquals(body.GetProperty("plan"), plain).Should().BeTrue($"{state}: {body.GetProperty("plan")} against {plain}");
    }
}
