using System.Net;
using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// An upgrade plan for every section a package can hold, for a tenant with its own documents that a
/// plan of the installed file has to leave alone, and the proof that a plan writes nothing in any of
/// the tables it could reach (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageUpgradeSectionTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageUpgradeSectionTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
    }

    private async Task<(string Tenant, HttpClient Client)> NewTenantAsync()
    {
        var tenant = await _callers.TenantAsync();
        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    private static string Outcome(JsonElement body, string section, string key) => PackageUpgradeCalls.Outcome(ItemFor(body, section, key)!.Value);

    /// <summary>The site type, which a package's <c>siteSettings</c> writes an entry of. It is not part of any package.</summary>
    private async Task StoreSiteTypeAsync(string tenant)
    {
        var site = Type("site", ("Name", "string"), ("Tagline", "string"));
        site.IsSingleton = true;
        await _callers.StoreInTenantAsync(tenant, site);
    }

    private static object SiteDoc(string tagline) =>
        new { status = "Published", data = new Dictionary<string, object> { ["Name"] = "Shop", ["Tagline"] = tagline } };

    // ----- a package with all seven sections -----

    private sealed record Seven(string Tenant, HttpClient Client, string Type, string Role, string Workflow, string Dropped, string Connector, string Shared);

    private static Dictionary<string, object> SevenFile(Seven n, string version, bool changed, bool dropWorkflow = false)
    {
        var workflows = new Dictionary<string, object>
        {
            [n.Workflow] = WorkflowDoc(n.Type, changed ? "https://hooks.example.com/two" : "https://hooks.example.com/one"),
        };
        if (!dropWorkflow)
        {
            workflows[n.Dropped] = WorkflowDoc(n.Type, "https://hooks.example.com/dropped");
        }

        return Manifest("seven-pack", version, null,
            ("contentTypes", new Dictionary<string, object> { [n.Type] = TypeDoc(changed ? "Posts" : "Post", "Number") }),
            ("numbering", new Dictionary<string, object> { [n.Type] = NumberDoc(changed ? "Q-" : "P-") }),
            ("roles", new Dictionary<string, object> { [n.Role] = RoleDoc(changed ? "second" : "first") }),
            ("permissionRules", new Dictionary<string, object> { [$"{n.Role}/{n.Type}"] = RuleDoc(changed) }),
            ("workflows", workflows),
            ("connectors", new Dictionary<string, object> { [n.Connector] = ConnectorDoc(changed ? "https://out.example.com/v2" : "https://out.example.com") }),
            ("siteSettings", new Dictionary<string, object> { ["site"] = SiteDoc(changed ? "Open daily" : "Open") }));
    }

    /// <summary>A tenant that runs version 1.0.0 of a package with every section, and a platform role that holds a rule on its type.</summary>
    private async Task<Seven> SevenInstalledAsync()
    {
        var (tenant, client) = await NewTenantAsync();
        await StoreSiteTypeAsync(tenant);
        var seven = new Seven(
            tenant, client, TestNames.Compact("post"), TestNames.Compact("Desk "), TestNames.Compact("notify-"),
            TestNames.Compact("dropped-"), TestNames.Slug("conn"), TestNames.Compact("Shared"));
        await InstallOkAsync(client, SevenFile(seven, "1.0.0", changed: false));
        await _callers.StoreInTenantAsync(null, new Role
        {
            Id = Guid.NewGuid(), Name = seven.Shared, IsPlatform = true,
            Permissions = [new ContentTypePermission { ContentTypeSlug = seven.Type, Read = new PermissionRule { Enabled = true } }],
        });
        return seven;
    }

    /// <summary>The tenant edits its role and the rule on it, its connector, and its site entry.</summary>
    private async Task EditSevenAsync(Seven n)
    {
        await EditRoleAsync(_callers, n.Tenant, n.Role, r =>
        {
            r.Description = "edited here";
            r.Permissions.Single(p => p.ContentTypeSlug == n.Type).Update = new PermissionRule { Enabled = true };
        });
        var connector = await _callers.InTenantAsync(n.Tenant, s => s.Query<Connector>().SingleAsync(c => c.Slug == n.Connector, Ct));
        connector!.BaseUrl = "https://edited.example.com";
        await _callers.StoreInTenantAsync(n.Tenant, connector);
        var site = await _callers.InTenantAsync(n.Tenant, s => s.Query<Content>().SingleAsync(c => c.ContentType == "site", Ct));
        site!.Data["Tagline"] = "edited here";
        await _callers.StoreInTenantAsync(n.Tenant, site);
    }

    [Fact]
    public async Task A_package_with_every_section_is_planned_in_each_of_them_and_the_edited_documents_need_a_decision()
    {
        var n = await SevenInstalledAsync();
        await EditSevenAsync(n);

        var body = await PlanUpgradeAsync(n.Client, SevenFile(n, "1.1.0", changed: true, dropWorkflow: true));

        ItemsOf(body).Should().HaveCount(8);
        Outcome(body, "contentTypes", n.Type).Should().Be("changed");
        Outcome(body, "numbering", n.Type).Should().Be("changed");
        Outcome(body, "roles", n.Role).Should().Be("needs-resolution");
        Outcome(body, "permissionRules", $"{n.Role}/{n.Type}").Should().Be("needs-resolution");
        Outcome(body, "workflows", n.Workflow).Should().Be("changed");
        Outcome(body, "workflows", n.Dropped).Should().Be("removed");
        Outcome(body, "connectors", n.Connector).Should().Be("needs-resolution");
        Outcome(body, "siteSettings", "site").Should().Be("needs-resolution");
        ChangesOf(body).Should().BeEquivalentTo(
            [$"contentTypes/{n.Type} change", $"numbering/{n.Type} change", $"workflows/{n.Workflow} change", $"workflows/{n.Dropped} destructive"]);
        UpgradeOf(body).GetProperty("notes").EnumerateArray().Select(x => x.GetString()).Should().NotContain(x => x!.Contains("could not be compared"));
        Details(ItemFor(body, "connectors", n.Connector)!.Value).Should().NotBeEmpty("a connector says what the new file's version would do to it");
        Details(ItemFor(body, "siteSettings", "site")!.Value).Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_plan_of_a_package_with_every_section_writes_nothing_in_any_table_it_could_reach()
    {
        var n = await SevenInstalledAsync();
        await EditSevenAsync(n);
        var before = await SnapshotAsync(n);

        var body = await PlanUpgradeAsync(n.Client, SevenFile(n, "1.1.0", changed: true, dropWorkflow: true));

        ItemsOf(body).Should().NotBeEmpty();
        body.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeTrue("the control: a workflow is planned for removal");
        (await SnapshotAsync(n)).Should().Be(before, "a plan stores no document, adds no row and writes no audit entry");

        var (install, installBody) = await PackageInstallAsync(n.Client, SevenFile(n, "1.1.0", changed: true), HashOf(SevenFile(n, "1.1.0", changed: true)));
        install.StatusCode.Should().Be(HttpStatusCode.Conflict, "install of another version is still refused");
        installBody.GetProperty("plan").GetProperty("errors").EnumerateArray().Single().GetString().Should().Contain("Upgrading is not supported yet.");
        (await SnapshotAsync(n)).Should().NotBe(before, "the control: the refused install writes its refusal record, and the snapshot sees it");
    }

    [Fact]
    public async Task A_plan_that_could_be_applied_without_consent_writes_nothing_either()
    {
        var n = await SevenInstalledAsync();
        var before = await SnapshotAsync(n);

        var body = await PlanUpgradeAsync(n.Client, SevenFile(n, "1.1.0", changed: true));

        ChangesOf(body).Should().HaveCountGreaterThan(5);
        body.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeFalse("the control: nothing here needs consent, so an apply would commit");
        ItemsOf(body).Select(PackageUpgradeCalls.Outcome).Should().OnlyContain(o => o == "changed");
        (await SnapshotAsync(n)).Should().Be(before);
    }

    private static List<string> ChangesOf(JsonElement body) => ChangesIn(body);

    /// <summary>Everything a plan could touch: documents of every section, the platform roles, the record and its file, the audit log, runs and jobs.</summary>
    private async Task<string> SnapshotAsync(Seven n)
    {
        var types = await _callers.InTenantAsync(n.Tenant, s => s.Query<ContentTypeDefinition>().OrderBy(t => t.Name).ToListAsync(Ct));
        var workflows = await _callers.InTenantAsync(n.Tenant, s => s.Query<WorkflowDefinition>().OrderBy(w => w.Name).ToListAsync(Ct));
        var connectors = await _callers.InTenantAsync(n.Tenant, s => s.Query<Connector>().OrderBy(c => c.Slug).ToListAsync(Ct));
        var secrets = await _callers.InTenantAsync(n.Tenant, s => s.Query<ConnectorSecret>().ToListAsync(Ct));
        var entries = await _callers.InTenantAsync(n.Tenant, s => s.Query<Content>().OrderBy(c => c.Id).ToListAsync(Ct));
        var runs = await _callers.InTenantAsync(n.Tenant, s => s.Query<WorkflowRun>().ToListAsync(Ct));
        var jobs = await _callers.InTenantAsync(n.Tenant, s => s.Query<FieldChange>().ToListAsync(Ct));
        var roles = await _callers.InTenantAsync(null, s => s.Query<Role>().Where(r => r.TenantSlug == n.Tenant || r.IsPlatform).OrderBy(r => r.Name).ToListAsync(Ct));
        var audit = await _callers.InTenantAsync(null, s => s.Query<AuditEvent>().Where(e => e.TenantSlug == n.Tenant).OrderBy(e => e.Id).ToListAsync(Ct));
        var record = await _callers.InTenantAsync(n.Tenant, s => s.LoadAsync<TenantPackage>(TenantPackage.SingletonId, Ct));
        var file = await _callers.InTenantAsync(n.Tenant, s => s.LoadAsync<TenantPackageFile>(TenantPackageFile.SingletonId, Ct));
        var tests = await _callers.InTenantAsync(n.Tenant, s => s.Query<ConfigTestCase>().ToListAsync(Ct));

        types!.Should().NotBeEmpty("the snapshot has something to compare");
        workflows!.Should().HaveCountGreaterThan(1);
        connectors!.Should().NotBeEmpty();
        entries!.Should().NotBeEmpty("the site entry");
        roles!.Should().Contain(r => r.IsPlatform).And.Contain(r => r.Name == n.Role);
        audit!.Should().NotBeEmpty();
        record.Should().NotBeNull();
        file.Should().NotBeNull();
        return JsonSerializer.Serialize(new { types, workflows, connectors, secrets, entries, runs, jobs, roles, auditIds = audit.Select(e => e.Id), record, file, tests });
    }

    // ----- one section at a time -----

    [Fact]
    public async Task A_connector_the_package_changes_is_planned_and_one_the_tenant_edited_needs_a_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var (plain, edited) = (TestNames.Slug("plain"), TestNames.Slug("edited"));
        Dictionary<string, object> File(string version, string url) => Manifest("conn-pack", version, null,
            ("connectors", new Dictionary<string, object> { [plain] = ConnectorDoc(url), [edited] = ConnectorDoc(url) }));
        await InstallOkAsync(client, File("1.0.0", "https://out.example.com"));
        var connector = await _callers.InTenantAsync(tenant, s => s.Query<Connector>().SingleAsync(c => c.Slug == edited, Ct));
        connector!.BaseUrl = "https://edited.example.com";
        await _callers.StoreInTenantAsync(tenant, connector);

        var body = await PlanUpgradeAsync(client, File("1.1.0", "https://out.example.com/v2"));

        ItemsOf(body).Should().HaveCount(2);
        Outcome(body, "connectors", plain).Should().Be("changed");
        Outcome(body, "connectors", edited).Should().Be("needs-resolution");
        ItemFor(body, "connectors", edited)!.Value.GetProperty("changedSinceInstall").GetBoolean().Should().BeTrue();
        ChangesOf(body).Should().Equal([$"connectors/{plain} change"], "the plan does not pick overwrite for the connector the tenant edited");
        (await _callers.InTenantAsync(tenant, s => s.Query<Connector>().SingleAsync(c => c.Slug == edited, Ct)))!.BaseUrl.Should().Be("https://edited.example.com");
    }

    [Fact]
    public async Task A_numbering_rule_the_package_changes_is_planned_and_one_the_tenant_edited_needs_a_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var (plain, edited) = (TestNames.Compact("plain"), TestNames.Compact("edited"));
        Dictionary<string, object> File(string version, string prefix) => Manifest("number-pack", version, null,
            ("contentTypes", new Dictionary<string, object> { [plain] = TypeDoc("Plain", "Number"), [edited] = TypeDoc("Edited", "Number") }),
            ("numbering", new Dictionary<string, object> { [plain] = NumberDoc(prefix), [edited] = NumberDoc(prefix) }));
        await InstallOkAsync(client, File("1.0.0", "P-"));
        var type = await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == edited, Ct));
        type!.Numbering!.Prefix = "X-";
        await _callers.StoreInTenantAsync(tenant, type);

        var body = await PlanUpgradeAsync(client, File("1.1.0", "Q-"));

        ItemsOf(body).Should().HaveCount(2);
        Outcome(body, "numbering", plain).Should().Be("changed");
        Outcome(body, "numbering", edited).Should().Be("needs-resolution");
        ChangesOf(body).Should().Equal([$"numbering/{plain} change"]);
        (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == edited, Ct)))!.Numbering!.Prefix.Should().Be("X-");
    }

    [Fact]
    public async Task A_site_setting_the_package_changes_is_planned_and_one_the_tenant_edited_needs_a_decision()
    {
        var (changed, edited) = (await NewTenantAsync(), await NewTenantAsync());
        Dictionary<string, object> File(string version, string tagline) => Manifest("site-pack", version, null,
            ("siteSettings", new Dictionary<string, object> { ["site"] = SiteDoc(tagline) }));
        foreach (var (tenant, client) in new[] { changed, edited })
        {
            await StoreSiteTypeAsync(tenant);
            await InstallOkAsync(client, File("1.0.0", "Open"));
        }

        var entry = await _callers.InTenantAsync(edited.Tenant, s => s.Query<Content>().SingleAsync(c => c.ContentType == "site", Ct));
        entry!.Data["Tagline"] = "edited here";
        await _callers.StoreInTenantAsync(edited.Tenant, entry);

        var untouched = await PlanUpgradeAsync(changed.Client, File("1.1.0", "Open daily"));
        var touched = await PlanUpgradeAsync(edited.Client, File("1.1.0", "Open daily"));

        ItemsOf(untouched).Should().ContainSingle();
        Outcome(untouched, "siteSettings", "site").Should().Be("changed");
        ChangesOf(untouched).Should().Equal(["siteSettings/site change"]);
        Outcome(touched, "siteSettings", "site").Should().Be("needs-resolution");
        ChangesOf(touched).Should().BeEmpty("the plan does not pick overwrite for the site entry the tenant edited");
        (await _callers.InTenantAsync(edited.Tenant, s => s.Query<Content>().SingleAsync(c => c.ContentType == "site", Ct)))!.Data["Tagline"].ToString().Should().Be("edited here");
    }

    // ----- the plan of the installed file leaves the tenant's own documents alone -----

    [Fact]
    public async Task A_workflow_of_the_tenant_with_a_run_in_flight_does_not_make_the_package_s_workflows_need_a_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("watched");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        var (packaged, mine) = (TestNames.Compact("packaged-"), TestNames.Compact("mine-"));
        await InstallOkAsync(client, Pack("1.0.0", workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/one") }));
        var own = new WorkflowDefinition { Id = Guid.NewGuid(), Name = mine, TriggerContentType = type, TriggerContentTypes = [type], TriggerEvents = ["Created"] };
        await _callers.StoreInTenantAsync(tenant, own);
        await _callers.StoreInTenantAsync(tenant, new WorkflowRun
        {
            Id = Guid.NewGuid(), WorkflowDefinitionId = own.Id, WorkflowName = mine, ContentId = Guid.NewGuid(), ContentType = type,
            TriggerEvent = "Created", TriggeringEventSequence = 1,
        });

        var body = await PlanUpgradeAsync(client, Pack("1.1.0", workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/two") }));

        Outcome(body, "workflows", packaged).Should().Be("changed", "a plan of the installed file does not delete the tenant's own workflow, so no run refuses it");
        ChangesOf(body).Should().Equal([$"workflows/{packaged} change"]);
        SectionErrors(body).Should().BeEmpty();
        NotesOf(body).Should().NotContain(n => n.Contains("could not be compared"));
        KeptIn(body, "workflows").Should().Be(1, "the tenant's own workflow");
    }

    [Fact]
    public async Task A_caller_without_the_platform_capability_is_not_refused_for_a_rule_the_tenant_holds_on_a_shared_role()
    {
        var (tenant, admin) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        var (role, shared) = (TestNames.Compact("Desk "), TestNames.Compact("Shared"));
        Dictionary<string, object> File(string version, bool create) => Manifest("rules-pack", version, null,
            ("roles", new Dictionary<string, object> { [role] = RoleDoc("first") }),
            ("permissionRules", new Dictionary<string, object> { [$"{role}/{type}"] = RuleDoc(create) }));
        await InstallOkAsync(admin, File("1.0.0", create: false));
        await _callers.StoreInTenantAsync(null, new Role
        {
            Id = Guid.NewGuid(), Name = shared, IsPlatform = true,
            Permissions = [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true } }],
        });
        var restricted = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig, SystemCapabilities.ManageRoles)]);

        var body = await PlanUpgradeAsync(restricted, File("1.1.0", create: true));

        Outcome(body, "permissionRules", $"{role}/{type}").Should().Be("changed", "the rule on the shared role is handed back, so it is not a removal this caller is refused");
        ChangesOf(body).Should().Equal([$"permissionRules/{role}/{type} change"]);
        body.GetProperty("plan").GetProperty("sections").EnumerateArray().SelectMany(s => s.GetProperty("refusals").EnumerateArray()).Should().BeEmpty();
        NotesOf(body).Should().NotContain(n => n.Contains("could not be compared"));
    }
}
