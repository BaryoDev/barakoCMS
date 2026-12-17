using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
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

    /// <summary>Edits the site entry through the route that saves an entry, as an admin would.</summary>
    private static async Task EditSiteAsync(ConfigCallers callers, string tenant, HttpClient client, string tagline)
    {
        var site = await callers.InTenantAsync(tenant, s => s.Query<Content>().SingleAsync(c => c.ContentType == "site", Ct));
        var response = await client.PutAsJsonAsync($"/api/contents/{site!.Id}", new
        {
            id = site.Id, data = new Dictionary<string, object> { ["Name"] = "Shop", ["Tagline"] = tagline },
        }, Ct);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>A test case that saves one entry of <paramref name="type"/> and expects no text message.</summary>
    private static object CaseDoc(string type, string description) => new
    {
        description,
        given = new { entries = new[] { new { @ref = "t1", type } } },
        when = new { @event = "save", entry = "t1" },
        expect = new { none = new[] { "sms" } },
    };

    /// <summary>The sections a solution package can carry: every provider the engine has that exports by default.</summary>
    private List<string> PackageSections()
    {
        using var scope = _fixture.Services.CreateScope();
        return [.. scope.ServiceProvider.GetServices<IConfigProvider>().Where(p => p.ExportsByDefault).Select(p => p.Section).Order(StringComparer.Ordinal)];
    }

    // ----- a package with every section -----

    private sealed record Every(
        string Tenant, HttpClient Client, string Type, string Role, string Workflow, string Dropped, string Connector, string Shared, string Case, string Screen, string Query);

    private static Dictionary<string, object> EveryFile(Every n, string version, bool changed, bool dropWorkflow = false)
    {
        var workflows = new Dictionary<string, object>
        {
            [n.Workflow] = WorkflowDoc(n.Type, changed ? "https://hooks.example.com/two" : "https://hooks.example.com/one"),
        };
        if (!dropWorkflow)
        {
            workflows[n.Dropped] = WorkflowDoc(n.Type, "https://hooks.example.com/dropped");
        }

        return Manifest("every-pack", version, null,
            ("contentTypes", new Dictionary<string, object> { [n.Type] = TypeDoc(changed ? "Posts" : "Post", "Number") }),
            ("numbering", new Dictionary<string, object> { [n.Type] = NumberDoc(changed ? "Q-" : "P-") }),
            ("roles", new Dictionary<string, object> { [n.Role] = RoleDoc(changed ? "second" : "first") }),
            ("permissionRules", new Dictionary<string, object> { [$"{n.Role}/{n.Type}"] = RuleDoc(changed) }),
            ("workflows", workflows),
            ("connectors", new Dictionary<string, object> { [n.Connector] = ConnectorDoc(changed ? "https://out.example.com/v2" : "https://out.example.com") }),
            ("siteSettings", new Dictionary<string, object> { ["site"] = SiteDoc(changed ? "Open daily" : "Open") }),
            ("queries", new Dictionary<string, object> { [n.Query] = QueryDoc(n, changed ? "Posts today" : "Posts") }),
            ("screens", new Dictionary<string, object> { [n.Screen] = ScreenDoc(n, changed ? "Posts desk" : "Post desk") }),
            ("tests", new Dictionary<string, object> { [n.Case] = CaseDoc(n.Type, changed ? "Saving a post, second" : "Saving a post") }));
    }

    /// <summary>A saved query over the package's type that returns the numbers of its entries.</summary>
    private static object QueryDoc(Every n, string name) =>
        new { name, contentType = n.Type, fields = new[] { "Number" } };

    /// <summary>A list screen of the package's type for the package's role.</summary>
    private static object ScreenDoc(Every n, string title) =>
        new { title, kind = "list", contentType = n.Type, fields = new[] { new { name = "Number" } }, actions = Array.Empty<object>(), roles = new[] { n.Role }, order = 0 };

    /// <summary>A tenant that runs version 1.0.0 of a package with every section, and a platform role that holds a rule on its type.</summary>
    private async Task<Every> EveryInstalledAsync()
    {
        var (tenant, client) = await NewTenantAsync();
        await StoreSiteTypeAsync(tenant);
        var every = new Every(
            tenant, client, TestNames.Compact("post"), TestNames.Compact("Desk "), TestNames.Compact("notify-"),
            TestNames.Compact("dropped-"), TestNames.Slug("conn"), TestNames.Compact("Shared"), TestNames.Slug("case"), TestNames.Slug("scr"), TestNames.Slug("qry"));
        var file = EveryFile(every, "1.0.0", changed: false);
        file.Keys.Where(k => k is not "version" and not "package").Order(StringComparer.Ordinal).Should().Equal(
            PackageSections(), "the package names every section the engine has a provider for, so a new one is not left out of these tests");
        await InstallOkAsync(client, file);
        await _callers.StoreInTenantAsync(null, new Role
        {
            Id = Guid.NewGuid(), Name = every.Shared, IsPlatform = true,
            Permissions = [new ContentTypePermission { ContentTypeSlug = every.Type, Read = new PermissionRule { Enabled = true } }],
        });
        return every;
    }

    /// <summary>The tenant edits its role and the rule on it, its connector, and its site entry.</summary>
    private async Task EditEveryAsync(Every n)
    {
        await EditRoleAsync(_callers, n.Tenant, n.Role, r =>
        {
            r.Description = "edited here";
            r.Permissions.Single(p => p.ContentTypeSlug == n.Type).Update = new PermissionRule { Enabled = true };
        });
        var connector = await _callers.InTenantAsync(n.Tenant, s => s.Query<Connector>().SingleAsync(c => c.Slug == n.Connector, Ct));
        connector!.BaseUrl = "https://edited.example.com";
        await _callers.StoreInTenantAsync(n.Tenant, connector);
        await EditSiteAsync(_callers, n.Tenant, n.Client, "edited here");
    }

    [Fact]
    public async Task A_package_with_every_section_is_planned_in_each_of_them_and_the_edited_documents_need_a_decision()
    {
        var n = await EveryInstalledAsync();
        await EditEveryAsync(n);

        var body = await PlanUpgradeAsync(n.Client, EveryFile(n, "1.1.0", changed: true, dropWorkflow: true));

        ItemsOf(body).Should().HaveCount(11);
        Outcome(body, "contentTypes", n.Type).Should().Be("changed");
        Outcome(body, "numbering", n.Type).Should().Be("changed");
        Outcome(body, "roles", n.Role).Should().Be("needs-resolution");
        Outcome(body, "permissionRules", $"{n.Role}/{n.Type}").Should().Be("needs-resolution");
        Outcome(body, "workflows", n.Workflow).Should().Be("changed");
        Outcome(body, "workflows", n.Dropped).Should().Be("removed");
        Outcome(body, "connectors", n.Connector).Should().Be("needs-resolution");
        Outcome(body, "siteSettings", "site").Should().Be("needs-resolution");
        Outcome(body, "queries", n.Query).Should().Be("changed", "a query converges, so a file that changes it is planned as a change and the tenant has not edited it");
        Outcome(body, "screens", n.Screen).Should().Be("changed", "a screen converges, so a file that changes it is planned as a change and the tenant has not edited it");
        Outcome(body, "tests", n.Case).Should().Be("changed");
        ChangesOf(body).Should().BeEquivalentTo(
            [$"contentTypes/{n.Type} change", $"numbering/{n.Type} change", $"workflows/{n.Workflow} change", $"workflows/{n.Dropped} destructive", $"queries/{n.Query} change", $"screens/{n.Screen} change", $"tests/{n.Case} change"]);
        UpgradeOf(body).GetProperty("notes").EnumerateArray().Select(x => x.GetString()).Should().NotContain(x => x!.Contains("could not be compared"));
        Details(ItemFor(body, "connectors", n.Connector)!.Value).Should().NotBeEmpty("a connector says what the new file's version would do to it");
        Details(ItemFor(body, "siteSettings", "site")!.Value).Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_plan_of_a_package_with_every_section_writes_nothing_in_any_table_it_could_reach()
    {
        var n = await EveryInstalledAsync();
        await EditEveryAsync(n);
        var before = await SnapshotAsync(n);

        var body = await PlanUpgradeAsync(n.Client, EveryFile(n, "1.1.0", changed: true, dropWorkflow: true));

        ItemsOf(body).Should().NotBeEmpty();
        body.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeTrue("the control: a workflow is planned for removal");
        (await SnapshotAsync(n)).Should().Be(before, "a plan stores no document, adds no row and writes no audit entry");

        var (install, installBody) = await PackageInstallAsync(n.Client, EveryFile(n, "1.1.0", changed: true), HashOf(EveryFile(n, "1.1.0", changed: true)));
        install.StatusCode.Should().Be(HttpStatusCode.Conflict, "install of another version is still refused");
        installBody.GetProperty("plan").GetProperty("errors").EnumerateArray().Single().GetString().Should().Contain("the plan says whether it can be installed as an upgrade");
        (await SnapshotAsync(n)).Should().NotBe(before, "the control: the refused install writes its refusal record, and the snapshot sees it");
    }

    [Fact]
    public async Task A_plan_that_could_be_applied_without_consent_writes_nothing_either()
    {
        var n = await EveryInstalledAsync();
        var before = await SnapshotAsync(n);

        var body = await PlanUpgradeAsync(n.Client, EveryFile(n, "1.1.0", changed: true));

        ChangesOf(body).Should().HaveCountGreaterThan(5);
        body.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeFalse("the control: nothing here needs consent, so an apply would commit");
        ItemsOf(body).Select(PackageUpgradeCalls.Outcome).Should().OnlyContain(o => o == "changed");
        (await SnapshotAsync(n)).Should().Be(before);
    }

    private static List<string> ChangesOf(JsonElement body) => ChangesIn(body);

    /// <summary>Everything a plan could touch: documents of every section, the platform roles, the record and its file, the audit log, runs and jobs.</summary>
    private async Task<string> SnapshotAsync(Every n)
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
        var screens = await _callers.InTenantAsync(n.Tenant, s => s.Query<barakoCMS.Features.Screens.ScreenDefinition>().OrderBy(x => x.Slug).ToListAsync(Ct));
        var queries = await _callers.InTenantAsync(n.Tenant, s => s.Query<QueryDefinition>().OrderBy(x => x.Slug).ToListAsync(Ct));

        types!.Should().NotBeEmpty("the snapshot has something to compare");
        workflows!.Should().HaveCountGreaterThan(1);
        connectors!.Should().NotBeEmpty();
        entries!.Should().NotBeEmpty("the site entry");
        roles!.Should().Contain(r => r.IsPlatform).And.Contain(r => r.Name == n.Role);
        audit!.Should().NotBeEmpty();
        record.Should().NotBeNull();
        file.Should().NotBeNull();
        tests!.Should().NotBeEmpty("the package's test case");
        screens!.Should().NotBeEmpty("the package's screen");
        queries!.Should().NotBeEmpty("the package's saved query");
        return JsonSerializer.Serialize(new { types, workflows, connectors, secrets, entries, runs, jobs, roles, auditIds = audit.Select(e => e.Id), record, file, tests, screens, queries });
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

        await EditSiteAsync(_callers, edited.Tenant, edited.Client, "edited here");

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
        // Made the way an admin makes one, so it is a workflow today's rules accept and only its run is in the way.
        var created = await client.PostAsJsonAsync("/api/workflows", new
        {
            name = mine, triggerContentType = type, triggerEvent = "Created",
            actions = new[] { new { type = "Webhook", parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/mine" } } },
        }, Ct);
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync(Ct));
        var own = (await _callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().SingleAsync(w => w.Name == mine, Ct)))!;
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(), WorkflowDefinitionId = own.Id, WorkflowName = mine, ContentId = Guid.NewGuid(), ContentType = type,
            TriggerEvent = "Created", TriggeringEventSequence = 1, NextDueAt = DateTimeOffset.UtcNow.AddDays(1),
        };
        await _callers.StoreInTenantAsync(tenant, run);

        var body = await PlanUpgradeAsync(client, Pack("1.1.0", workflows: new() { [packaged] = WorkflowDoc(type, "https://hooks.example.com/two") }));

        (await _callers.InTenantAsync(tenant, s => s.LoadAsync<WorkflowRun>(run.Id, Ct)))!.Status.Should().Be(
            RunStatus.Pending, "the control: the run was in flight for the whole plan, so a staged delete of its workflow would have been refused");
        Outcome(body, "workflows", packaged).Should().Be("changed", "a plan of the installed file does not delete the tenant's own workflow, so no run refuses it");
        ChangesOf(body).Should().Equal([$"workflows/{packaged} change"]);
        SectionErrors(body).Should().BeEmpty();
        NotesOf(body).Should().NotContain(n => n.Contains("could not be compared"));
        KeptIn(body, "workflows").Should().Be(1, "the tenant's own workflow");
    }

    // ----- test cases -----

    [Fact]
    public async Task A_test_case_the_package_changes_is_planned_and_one_the_tenant_edited_needs_a_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("ticket");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        var (plain, edited) = (TestNames.Slug("plain"), TestNames.Slug("edited"));
        Dictionary<string, object> Cases(string plainText, string editedText) =>
            new() { [plain] = CaseDoc(type, plainText), [edited] = CaseDoc(type, editedText) };
        await InstallOkAsync(client, Manifest("case-pack", "1.0.0", null, ("tests", Cases("Saving a ticket", "Saving a ticket"))));
        // Edited the way an admin edits a case: an apply of the tests section, which holds both cases so nothing is removed.
        var (applied, appliedBody) = await ApplyAsync(client, new Dictionary<string, object> { ["version"] = 1, ["tests"] = Cases("Saving a ticket", "Edited here") });
        applied.StatusCode.Should().Be(HttpStatusCode.OK, appliedBody.ToString());

        var body = await PlanUpgradeAsync(client, Manifest("case-pack", "1.1.0", null, ("tests", Cases("Saving a ticket, second", "Saving a ticket, second"))));

        ItemsOf(body).Should().HaveCount(2);
        Outcome(body, "tests", plain).Should().Be("changed");
        Outcome(body, "tests", edited).Should().Be("needs-resolution");
        ItemFor(body, "tests", edited)!.Value.GetProperty("changedSinceInstall").GetBoolean().Should().BeTrue();
        Details(ItemFor(body, "tests", edited)!.Value).Should().Contain("description changes", "what replacing the tenant's case would do");
        ChangesOf(body).Should().Equal([$"tests/{plain} change"], "the plan does not pick overwrite for the case the tenant edited");
        (await _callers.InTenantAsync(tenant, s => s.Query<ConfigTestCase>().SingleAsync(c => c.Key == edited, Ct)))!.Body.Description.Should().Be("Edited here");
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
