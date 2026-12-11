using System.Net;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// An upgrade never changes more than the plan its token names, and never destroys anything the caller
/// did not allow: destructive changes, an overwrite that adds one, a plan that moved, and what a removal
/// of a connector says it does with the secrets it holds (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageUpgradeConsentTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageUpgradeConsentTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
    }

    private async Task<(string Tenant, HttpClient Client)> NewTenantAsync()
    {
        var tenant = await _callers.TenantAsync();
        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    private static async Task InstallAsync(HttpClient client, object document)
    {
        var (response, body) = await PlanThenInstallAsync(client, document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
    }

    /// <summary>A tenant that runs 1.0.0 with two workflows, and the 1.1.0 file that drops the first.</summary>
    private async Task<(string Tenant, HttpClient Client, string Dropped, string Kept, string Type, Dictionary<string, object> First, Dictionary<string, object> Next)> DroppedWorkflowAsync()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(_callers, tenant);
        var (dropped, kept) = (TestNames.Compact("dropped-"), TestNames.Compact("kept-"));
        Dictionary<string, object> File(string version, bool both) => Pack(version, workflows: both
            ? new() { [dropped] = WorkflowDoc(type, "https://hooks.example.com/dropped"), [kept] = WorkflowDoc(type, "https://hooks.example.com/kept") }
            : new() { [kept] = WorkflowDoc(type, "https://hooks.example.com/kept") });
        var first = File("1.0.0", both: true);
        await InstallAsync(client, first);
        return (tenant, client, dropped, kept, type, first, File("1.1.0", both: false));
    }

    [Fact]
    public async Task A_destructive_change_without_allowDestructive_answers_409_and_applies_nothing()
    {
        var (tenant, client, dropped, _, _, first, next) = await DroppedWorkflowAsync();
        var plan = await PlanTokenBodyAsync(client, next);
        plan.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeTrue("the control: the plan removes a workflow");

        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan), allowDestructive: false);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ChangesIn(body).Should().Equal([$"workflows/{dropped} destructive"], "the answer carries the plan that was refused");
        (await HasWorkflowAsync(_callers, tenant, dropped)).Should().BeTrue();
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(HashOf(first));
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
        var refused = (await AuditAsync(_callers, tenant, "config.refused")).Single();
        refused.Metadata!["status"].ToString().Should().Be("409");
        refused.Metadata["destructive"].ToString().Should().Be("1");
        refused.Metadata["fromVersion"].ToString().Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_destructive_change_with_allowDestructive_and_the_token_of_that_plan_is_applied()
    {
        var (tenant, client, dropped, kept, _, _, next) = await DroppedWorkflowAsync();
        var token = TokenOf(await PlanTokenBodyAsync(client, next));

        var (response, body) = await UpgradeAsync(client, next, token, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await HasWorkflowAsync(_callers, tenant, dropped)).Should().BeFalse();
        (await HasWorkflowAsync(_callers, tenant, kept)).Should().BeTrue();
        (await AuditAsync(_callers, tenant, "package.upgraded")).Single().Metadata!["destructive"].ToString().Should().Be("1");
    }

    [Fact]
    public async Task A_plan_that_moved_since_the_token_answers_409_even_with_allowDestructive_and_applies_nothing()
    {
        var (tenant, client, dropped, kept, _, _, next) = await DroppedWorkflowAsync();
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        var droppedId = (await _callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().SingleAsync(w => w.Name == dropped, Ct)))!.Id;
        await DeleteAsync<WorkflowDefinition>(_fixture, tenant, droppedId);

        var (response, body) = await UpgradeAsync(client, next, token, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("expectPlan").And.Contain("Plan again");
        (await HasWorkflowAsync(_callers, tenant, kept)).Should().BeTrue();
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0", "the stale token recorded nothing");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
        (await AuditAsync(_callers, tenant, "config.refused")).Single().Metadata!["status"].ToString().Should().Be("409");
    }

    [Fact]
    public async Task A_destructive_change_that_was_not_in_the_plan_the_token_names_is_not_allowed_by_allowDestructive()
    {
        var (tenant, client, dropped, kept, type, _, next) = await DroppedWorkflowAsync();
        var droppedId = (await _callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().SingleAsync(w => w.Name == dropped, Ct)))!.Id;
        await DeleteAsync<WorkflowDefinition>(_fixture, tenant, droppedId);
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        ChangesIn(await PlanTokenBodyAsync(client, next)).Should().BeEmpty("the control: the plan the token names removes nothing");
        // The tenant puts the workflow back, exactly as the installed file has it, after the plan was made.
        var (_, applied) = await ApplyAsync(client, new Dictionary<string, object>
        {
            ["version"] = 1,
            ["workflows"] = new Dictionary<string, object>
            {
                [dropped] = WorkflowDoc(type, "https://hooks.example.com/dropped"),
                [kept] = WorkflowDoc(type, "https://hooks.example.com/kept"),
            },
        });
        applied.GetProperty("applied").GetBoolean().Should().BeTrue(applied.ToString());

        var (response, body) = await UpgradeAsync(client, next, token, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        (await HasWorkflowAsync(_callers, tenant, dropped)).Should().BeTrue("the removal was never part of the plan that was reviewed");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");

        var fresh = TokenOf(await PlanTokenBodyAsync(client, next));
        var (second, secondBody) = await UpgradeAsync(client, next, fresh, allowDestructive: true);
        second.StatusCode.Should().Be(HttpStatusCode.OK, "the control: planned again, the removal is in the plan and allowed: " + secondBody);
        (await HasWorkflowAsync(_callers, tenant, dropped)).Should().BeFalse();
    }

    /// <summary>A role the tenant edited, and the 1.1.0 file that overwrites it with one that loses a capability.</summary>
    private async Task<(string Tenant, HttpClient Client, string Role, Dictionary<string, object> Next)> LosingRoleAsync()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        object Doc(string description, params string[] capabilities) => new { description, systemCapabilities = capabilities, requireMfa = false };
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = Doc("first", "view_audit_log", "view_jobs") }));
        await EditRoleAsync(_callers, tenant, role, r => r.Description = "edited here");
        return (tenant, client, role, Pack("1.1.0", roles: new() { [role] = Doc("second", "view_audit_log") }));
    }

    [Fact]
    public async Task An_overwrite_that_loses_a_capability_is_a_destructive_change_of_the_plan_made_with_the_resolution()
    {
        var (_, client, role, next) = await LosingRoleAsync();
        var overwrite = new Dictionary<string, string> { [$"roles/{role}"] = "overwrite" };

        var plain = await PlanTokenBodyAsync(client, next);
        var resolved = await PlanTokenBodyAsync(client, next, overwrite);

        plain.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeFalse("the plan without resolutions keeps the tenant's role");
        resolved.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeTrue("the overwrite adds a destructive change");
        ChangesIn(resolved).Should().Equal([$"roles/{role} destructive"]);
        TokenOf(resolved).Should().NotBe(TokenOf(plain));
    }

    [Fact]
    public async Task The_token_of_the_plan_without_resolutions_does_not_allow_an_overwrite_that_loses_a_capability()
    {
        var (tenant, client, role, next) = await LosingRoleAsync();
        var overwrite = new Dictionary<string, string> { [$"roles/{role}"] = "overwrite" };
        var plainToken = TokenOf(await PlanTokenBodyAsync(client, next));

        var (response, body) = await UpgradeAsync(client, next, plainToken, overwrite, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("expectPlan");
        var stored = await RoleAsync(_callers, tenant, role);
        stored.Description.Should().Be("edited here");
        stored.SystemCapabilities.Should().BeEquivalentTo("view_audit_log", "view_jobs");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task The_token_of_the_plan_made_with_the_resolution_allows_the_overwrite_with_allowDestructive()
    {
        var (tenant, client, role, next) = await LosingRoleAsync();

        var (response, body) = await PlanThenUpgradeAsync(client, next, new Dictionary<string, string> { [$"roles/{role}"] = "overwrite" }, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var stored = await RoleAsync(_callers, tenant, role);
        stored.Description.Should().Be("second");
        stored.SystemCapabilities.Should().BeEquivalentTo("view_audit_log");
    }

    [Fact]
    public async Task An_overwrite_that_loses_a_capability_without_allowDestructive_answers_409_with_the_right_token()
    {
        var (tenant, client, role, next) = await LosingRoleAsync();

        var (response, body) = await PlanThenUpgradeAsync(client, next, new Dictionary<string, string> { [$"roles/{role}"] = "overwrite" }, allowDestructive: false);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ChangesIn(body).Should().Equal([$"roles/{role} destructive"]);
        (await RoleAsync(_callers, tenant, role)).SystemCapabilities.Should().BeEquivalentTo("view_audit_log", "view_jobs");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_connector_the_package_drops_says_in_its_item_that_its_secrets_are_kept_and_the_removal_keeps_them()
    {
        var (tenant, client) = await NewTenantAsync();
        var (dropped, same) = (TestNames.Slug("gone"), TestNames.Slug("stay"));
        Dictionary<string, object> File(string version, bool both) => Manifest("connector-pack", version, null,
            ("connectors", both
                ? new Dictionary<string, object> { [dropped] = ConnectorDoc("https://one.example.com"), [same] = ConnectorDoc("https://two.example.com") }
                : new Dictionary<string, object> { [same] = ConnectorDoc("https://two.example.com") }));
        await InstallAsync(client, File("1.0.0", both: true));
        var connector = (await _callers.InTenantAsync(tenant, s => s.Query<Connector>().SingleAsync(c => c.Slug == dropped, Ct)))!;
        await _callers.StoreInTenantAsync(tenant, new ConnectorSecret { Id = Guid.NewGuid(), ConnectorId = connector.Id, Key = "ApiToken", ProtectedValue = "not-a-real-ciphertext" });
        var next = File("1.1.0", both: false);

        var plan = await PlanTokenBodyAsync(client, next);

        var item = ItemFor(plan, "connectors", dropped)!.Value;
        Outcome(item).Should().Be("removed");
        item.GetProperty("summary").GetString().Should().Contain("keeps the secrets it holds until it is erased");
        Details(item).Should().ContainSingle().Which.Should().Contain("marked deleted").And.Contain("stored secrets stay").And.Contain("Nothing here erases them");

        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan), allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var after = (await _callers.InTenantAsync(tenant, s => s.Query<Connector>().SingleAsync(c => c.Slug == dropped, Ct)))!;
        after.DeletedAt.Should().NotBeNull("the connector is marked deleted, as the delete route does it");
        (await _callers.InTenantAsync(tenant, s => s.Query<ConnectorSecret>().CountAsync(x => x.ConnectorId == connector.Id, Ct)))
            .Should().Be(1, "the removal does not erase the secrets");
    }

    [Fact]
    public async Task An_edited_connector_the_package_drops_says_the_same_in_the_item_that_asks_for_a_decision()
    {
        var (tenant, client) = await NewTenantAsync();
        var (dropped, same) = (TestNames.Slug("gone"), TestNames.Slug("stay"));
        Dictionary<string, object> File(string version, bool both) => Manifest("connector-pack", version, null,
            ("connectors", both
                ? new Dictionary<string, object> { [dropped] = ConnectorDoc("https://one.example.com"), [same] = ConnectorDoc("https://two.example.com") }
                : new Dictionary<string, object> { [same] = ConnectorDoc("https://two.example.com") }));
        await InstallAsync(client, File("1.0.0", both: true));
        var connector = (await _callers.InTenantAsync(tenant, s => s.Query<Connector>().SingleAsync(c => c.Slug == dropped, Ct)))!;
        connector.BaseUrl = "https://edited.example.com";
        await _callers.StoreInTenantAsync(tenant, connector);

        var plan = await PlanTokenBodyAsync(client, File("1.1.0", both: false));

        var item = ItemFor(plan, "connectors", dropped)!.Value;
        Outcome(item).Should().Be("needs-resolution");
        Details(item).Should().Contain(d => d.Contains("stored secrets stay") && d.Contains("Nothing here erases them"));
    }
}
