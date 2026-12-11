using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// A package written with a content type name that is not in the form the engine stores it in
/// (<c>BlogPost</c> is stored as <c>blogpost</c>) is read as the tenant's own document on a tenant
/// that touched nothing, and as an edit on one that did (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageUpgradeKeyTests
{
    private readonly ConfigCallers _callers;

    public PackageUpgradeKeyTests(IntegrationTestFixture fixture) => _callers = new ConfigCallers(fixture);

    private async Task<(string Tenant, HttpClient Client)> NewTenantAsync()
    {
        var tenant = await _callers.TenantAsync();
        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    private static string OutcomeOf(JsonElement body, string section, string key) => Outcome(ItemFor(body, section, key)!.Value);

    // ----- content types -----

    [Fact]
    public async Task A_content_type_written_with_capitals_that_the_tenant_did_not_touch_is_planned_as_changed()
    {
        var (_, client) = await NewTenantAsync();
        var name = Mixed("post");
        Dictionary<string, object> File(string version, string display) =>
            Manifest("typed-pack", version, null, ("contentTypes", new Dictionary<string, object> { [name] = TypeDoc(display, "Title") }));
        await InstallOkAsync(client, File("1.0.0", "Post"));

        var body = await PlanUpgradeAsync(client, File("1.1.0", "Posts"));

        ItemsOf(body).Should().ContainSingle();
        var item = ItemFor(body, "contentTypes", name)!.Value;
        Outcome(item).Should().Be("changed");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeFalse("the tenant holds the type as the engine stored it, which is not an edit");
        ChangesIn(body).Should().Equal([$"contentTypes/{name} change"]);
        KeptIn(body, "contentTypes").Should().Be(0);
    }

    [Fact]
    public async Task A_content_type_written_with_capitals_that_the_tenant_edited_needs_a_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var name = Mixed("post");
        Dictionary<string, object> File(string version, string display) =>
            Manifest("typed-pack", version, null, ("contentTypes", new Dictionary<string, object> { [name] = TypeDoc(display, "Title") }));
        await InstallOkAsync(client, File("1.0.0", "Post"));
        var stored = (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == name.ToLowerInvariant(), Ct)))!;
        stored.Fields.Add(new FieldDefinition { Name = "Notes", DisplayName = "Notes", Type = "string" });
        await _callers.StoreInTenantAsync(tenant, stored);

        var body = await PlanUpgradeAsync(client, File("1.1.0", "Posts"));

        ItemsOf(body).Should().ContainSingle();
        var item = ItemFor(body, "contentTypes", name)!.Value;
        Outcome(item).Should().Be("needs-resolution");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeTrue();
        Details(item).Should().Contain(d => d.Contains("field 'Notes' is removed"), "choosing the new file's version would remove the field the tenant added");
    }

    // ----- numbering -----

    [Fact]
    public async Task A_numbering_rule_keyed_with_capitals_is_read_as_untouched_until_the_tenant_edits_it()
    {
        var (tenant, client) = await NewTenantAsync();
        var (name, other) = (Mixed("post"), Mixed("memo"));
        Dictionary<string, object> File(string version, string prefix) => Manifest("number-pack", version, null,
            ("contentTypes", new Dictionary<string, object> { [name] = TypeDoc("Post", "Number"), [other] = TypeDoc("Memo", "Number") }),
            ("numbering", new Dictionary<string, object> { [name] = NumberDoc(prefix), [other] = NumberDoc(prefix) }));
        await InstallOkAsync(client, File("1.0.0", "P-"));
        var stored = (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == other.ToLowerInvariant(), Ct)))!;
        stored.Numbering!.Prefix = "X-";
        await _callers.StoreInTenantAsync(tenant, stored);

        var body = await PlanUpgradeAsync(client, File("1.1.0", "Q-"));

        ItemsOf(body).Should().HaveCount(2);
        var untouched = ItemFor(body, "numbering", name)!.Value;
        Outcome(untouched).Should().Be("changed");
        untouched.GetProperty("changedSinceInstall").GetBoolean().Should().BeFalse();
        OutcomeOf(body, "numbering", other).Should().Be("needs-resolution");
        ChangesIn(body).Should().Equal([$"numbering/{name} change"]);
    }

    [Fact]
    public async Task A_content_type_the_new_file_adds_that_the_tenant_holds_stored_with_capitals_needs_a_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        // Stored as a module seeds a type, with its capitals, so the stored key is not the form a file uses.
        var stored = Mixed("order");
        var lower = stored.ToLowerInvariant();
        await _callers.StoreInTenantAsync(tenant, Type(stored, ("Title", "string")));
        await InstallOkAsync(client, Manifest("typed-pack", "1.0.0", null, ("roles", new Dictionary<string, object> { [role] = RoleDoc("first") })));

        var body = await PlanUpgradeAsync(client, Manifest("typed-pack", "1.1.0", null,
            ("roles", new Dictionary<string, object> { [role] = RoleDoc("first") }),
            ("contentTypes", new Dictionary<string, object> { [lower] = TypeDoc("Orders", "Title") })));

        ItemsOf(body).Should().ContainSingle();
        var item = ItemFor(body, "contentTypes", lower)!.Value;
        item.GetProperty("change").GetString().Should().Be("added");
        Outcome(item).Should().Be("needs-resolution", "the tenant already holds the type, so applying the file would change it, not create it");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeTrue();
        ChangesIn(body).Should().BeEmpty("the plan keeps the tenant's type");
    }

    [Fact]
    public async Task A_content_type_the_new_file_spells_with_other_capitals_is_one_item_and_not_a_drop_and_an_add()
    {
        var (_, client) = await NewTenantAsync();
        var name = Mixed("post");
        var lower = name.ToLowerInvariant();
        await InstallOkAsync(client, Manifest("typed-pack", "1.0.0", null, ("contentTypes", new Dictionary<string, object> { [name] = TypeDoc("Post", "Title") })));

        var body = await PlanUpgradeAsync(client, Manifest("typed-pack", "1.1.0", null, ("contentTypes", new Dictionary<string, object> { [lower] = TypeDoc("Posts", "Title") })));

        ItemsOf(body).Should().ContainSingle("the provider stores both spellings as one type");
        var item = ItemFor(body, "contentTypes", lower)!.Value;
        Outcome(item).Should().Be("changed");
        item.GetProperty("change").GetString().Should().Be("changed");
        ChangesIn(body).Should().Equal([$"contentTypes/{lower} change"]);
    }

    // ----- permission rules -----

    private static Dictionary<string, object> RulesFile(string version, string role, string type, bool create) => Manifest("rules-pack", version, null,
        ("contentTypes", new Dictionary<string, object> { [type] = TypeDoc("Post", "Title") }),
        ("roles", new Dictionary<string, object> { [role] = RoleDoc("first") }),
        ("permissionRules", new Dictionary<string, object> { [$"{role}/{type}"] = RuleDoc(create) }));

    [Fact]
    public async Task A_rule_keyed_by_a_type_with_capitals_is_planned_as_changed_when_untouched_and_needs_a_decision_when_edited()
    {
        var (untouchedTenant, untouchedClient) = await NewTenantAsync();
        var (editedTenant, editedClient) = await NewTenantAsync();
        var (role, type) = (TestNames.Compact("Desk "), Mixed("post"));
        foreach (var client in new[] { untouchedClient, editedClient })
        {
            await InstallOkAsync(client, RulesFile("1.0.0", role, type, create: false));
        }

        await EditRoleAsync(_callers, editedTenant, role, r => r.Permissions.Single().Update = new PermissionRule { Enabled = true });

        var untouched = await PlanUpgradeAsync(untouchedClient, RulesFile("1.1.0", role, type, create: true));
        var edited = await PlanUpgradeAsync(editedClient, RulesFile("1.1.0", role, type, create: true));

        var key = $"{role}/{type}";
        ItemsOf(untouched).Should().ContainSingle();
        OutcomeOf(untouched, "permissionRules", key).Should().Be("changed");
        ChangesIn(untouched).Should().Equal([$"permissionRules/{key} change"]);
        ItemsOf(edited).Should().ContainSingle();
        OutcomeOf(edited, "permissionRules", key).Should().Be("needs-resolution");
        ChangesIn(edited).Should().BeEmpty("the plan does not pick overwrite");
        untouchedTenant.Should().NotBe(editedTenant);
    }

    [Fact]
    public async Task A_rule_the_new_file_adds_on_a_type_the_tenant_already_holds_one_for_is_one_decision_and_no_false_error()
    {
        var (tenant, client) = await NewTenantAsync();
        var (type, role, other) = (TestNames.Compact("post"), TestNames.Compact("Desk "), TestNames.Compact("Other "));
        // The tenant's own role holds a rule on the type, stored in the form the engine keeps it in. The file spells the type with capitals.
        var spelled = char.ToUpperInvariant(type[0]) + type[1..];
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        await _callers.StoreInTenantAsync(null, new Role
        {
            Id = Guid.NewGuid(), Name = role, TenantSlug = tenant, SystemCapabilities = ["view_audit_log"],
            Permissions = [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true } }],
        });
        Dictionary<string, object> File(string version, string description, bool withRule)
        {
            var sections = new List<(string, object)> { ("roles", new Dictionary<string, object> { [other] = RoleDoc(description) }) };
            if (withRule)
            {
                sections.Add(("permissionRules", new Dictionary<string, object> { [$"{role}/{spelled}"] = RuleDoc(true) }));
            }

            return Manifest("rules-pack", version, null, [.. sections]);
        }

        await InstallOkAsync(client, File("1.0.0", "first", withRule: false));

        var body = await PlanUpgradeAsync(client, File("1.1.0", "second", withRule: true));

        SectionErrors(body).Should().BeEmpty("the rule the tenant holds is handed back once, under the key the file uses");
        var item = ItemFor(body, "permissionRules", $"{role}/{spelled}")!.Value;
        Outcome(item).Should().Be("needs-resolution");
        item.GetProperty("summary").GetString().Should().Contain("Replacing it would change role");
        ChangesIn(body).Should().Equal([$"roles/{other} change"]);
    }
}
