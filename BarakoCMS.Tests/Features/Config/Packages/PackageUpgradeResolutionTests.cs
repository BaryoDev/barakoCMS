using System.Net;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// What each resolution does to an item that needs a decision, what is refused when one is missing or
/// wrong, and that a plan asked for with the resolutions returns the token the install takes (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageUpgradeResolutionTests
{
    private readonly ConfigCallers _callers;
    private readonly IntegrationTestFixture _fixture;

    public PackageUpgradeResolutionTests(IntegrationTestFixture fixture)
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

    private async Task<string> DescriptionOfAsync(string tenant, string role) => (await RoleAsync(_callers, tenant, role)).Description;

    /// <summary>A tenant that installed 1.0.0 with one role and edited it, and the 1.1.0 file that changes the role.</summary>
    private async Task<(string Tenant, HttpClient Client, string Role, Dictionary<string, object> Next)> EditedRoleAsync()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        await EditRoleAsync(_callers, tenant, role, r => r.Description = "edited here");
        return (tenant, client, role, Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }));
    }

    [Fact]
    public async Task Keep_leaves_the_tenants_version_of_an_edited_item_and_still_applies_the_rest()
    {
        var (tenant, client) = await NewTenantAsync();
        var (edited, plain) = (TestNames.Compact("Desk "), TestNames.Compact("Plain "));
        await InstallAsync(client, Pack("1.0.0", roles: new() { [edited] = RoleDoc("first"), [plain] = RoleDoc("first") }));
        await EditRoleAsync(_callers, tenant, edited, r => r.Description = "edited here");
        var next = Pack("1.1.0", roles: new() { [edited] = RoleDoc("second"), [plain] = RoleDoc("second") });

        var (response, body) = await PlanThenUpgradeAsync(client, next, new Dictionary<string, string> { [$"roles/{edited}"] = "keep" });

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        ChangesIn(body).Should().Equal([$"roles/{plain} change"]);
        (await DescriptionOfAsync(tenant, edited)).Should().Be("edited here");
        (await DescriptionOfAsync(tenant, plain)).Should().Be("second", "the control: the upgrade ran");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.1.0", "keeping an item is a decision, and the upgrade is recorded");
    }

    [Fact]
    public async Task Overwrite_replaces_the_tenants_version_of_an_edited_item_with_the_new_files()
    {
        var (tenant, client, role, next) = await EditedRoleAsync();

        var (response, body) = await PlanThenUpgradeAsync(client, next, new Dictionary<string, string> { [$"roles/{role}"] = "overwrite" });

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        ChangesIn(body).Should().Equal([$"roles/{role} change"]);
        (await DescriptionOfAsync(tenant, role)).Should().Be("second");
    }

    [Fact]
    public async Task Overwrite_is_also_the_way_to_take_a_key_the_new_file_adds_that_the_tenant_already_holds()
    {
        var (tenant, client) = await NewTenantAsync();
        var (anchor, held) = (TestNames.Compact("Anchor "), TestNames.Compact("Held "));
        await InstallAsync(client, Pack("1.0.0", roles: new() { [anchor] = RoleDoc("first") }));
        await _callers.StoreInTenantAsync(null, new Role { Id = Guid.NewGuid(), Name = held, TenantSlug = tenant, Description = "mine", SystemCapabilities = ["view_audit_log"] });
        var next = Pack("1.1.0", roles: new() { [anchor] = RoleDoc("first"), [held] = RoleDoc("package's") });

        var (response, body) = await PlanThenUpgradeAsync(client, next, new Dictionary<string, string> { [$"roles/{held}"] = "overwrite" });

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await DescriptionOfAsync(tenant, held)).Should().Be("package's");
    }

    [Fact]
    public async Task Keep_leaves_a_workflow_the_package_drops_and_the_tenant_edited()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(_callers, tenant);
        var (dropped, same) = (TestNames.Compact("dropped-"), TestNames.Compact("same-"));
        await InstallAsync(client, Pack("1.0.0", workflows: new()
        {
            [dropped] = WorkflowDoc(type, "https://hooks.example.com/dropped"),
            [same] = WorkflowDoc(type, "https://hooks.example.com/same"),
        }));
        await EditWorkflowAsync(_callers, tenant, dropped, w => w.Enabled = false);
        var next = Pack("1.1.0", workflows: new() { [same] = WorkflowDoc(type, "https://hooks.example.com/same") });

        var (response, body) = await PlanThenUpgradeAsync(client, next, new Dictionary<string, string> { [$"workflows/{dropped}"] = "keep" });

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await HasWorkflowAsync(_callers, tenant, dropped)).Should().BeTrue();
        (await _callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().SingleAsync(w => w.Name == dropped, Ct)))!.Enabled
            .Should().BeFalse("the tenant's edit stays");
    }

    [Fact]
    public async Task Remove_deletes_a_workflow_the_package_drops_and_the_tenant_edited_when_destructive_changes_are_allowed()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(_callers, tenant);
        var (dropped, same) = (TestNames.Compact("dropped-"), TestNames.Compact("same-"));
        await InstallAsync(client, Pack("1.0.0", workflows: new()
        {
            [dropped] = WorkflowDoc(type, "https://hooks.example.com/dropped"),
            [same] = WorkflowDoc(type, "https://hooks.example.com/same"),
        }));
        await EditWorkflowAsync(_callers, tenant, dropped, w => w.Enabled = false);
        var next = Pack("1.1.0", workflows: new() { [same] = WorkflowDoc(type, "https://hooks.example.com/same") });

        var (response, body) = await PlanThenUpgradeAsync(client, next, new Dictionary<string, string> { [$"workflows/{dropped}"] = "remove" }, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        ChangesIn(body).Should().Equal([$"workflows/{dropped} destructive"]);
        (await HasWorkflowAsync(_callers, tenant, dropped)).Should().BeFalse();
        (await HasWorkflowAsync(_callers, tenant, same)).Should().BeTrue();
    }

    [Fact]
    public async Task Remove_is_not_consent_to_a_destructive_change_and_answers_409_with_nothing_applied()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(_callers, tenant);
        var (dropped, same) = (TestNames.Compact("dropped-"), TestNames.Compact("same-"));
        await InstallAsync(client, Pack("1.0.0", workflows: new()
        {
            [dropped] = WorkflowDoc(type, "https://hooks.example.com/dropped"),
            [same] = WorkflowDoc(type, "https://hooks.example.com/same"),
        }));
        await EditWorkflowAsync(_callers, tenant, dropped, w => w.Enabled = false);
        var next = Pack("1.1.0", workflows: new() { [same] = WorkflowDoc(type, "https://hooks.example.com/same") });

        var (response, body) = await PlanThenUpgradeAsync(client, next, new Dictionary<string, string> { [$"workflows/{dropped}"] = "remove" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        (await HasWorkflowAsync(_callers, tenant, dropped)).Should().BeTrue();
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task An_item_that_needs_a_decision_and_has_none_answers_409_and_applies_nothing_not_even_the_rest()
    {
        var (tenant, client) = await NewTenantAsync();
        var (edited, plain) = (TestNames.Compact("Desk "), TestNames.Compact("Plain "));
        await InstallAsync(client, Pack("1.0.0", roles: new() { [edited] = RoleDoc("first"), [plain] = RoleDoc("first") }));
        await EditRoleAsync(_callers, tenant, edited, r => r.Description = "edited here");
        var next = Pack("1.1.0", roles: new() { [edited] = RoleDoc("second"), [plain] = RoleDoc("second") });
        var token = TokenOf(await PlanTokenBodyAsync(client, next));

        var (response, body) = await UpgradeAsync(client, next, token);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain($"roles/{edited}").And.Contain("need a decision");
        ErrorsOf(body)[0].Should().NotContain($"roles/{plain}", "the other item needs none");
        (await DescriptionOfAsync(tenant, plain)).Should().Be("first", "the whole upgrade is refused");
        (await DescriptionOfAsync(tenant, edited)).Should().Be("edited here");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        var refused = (await AuditAsync(_callers, tenant, "config.refused")).Single();
        refused.Metadata!["status"].ToString().Should().Be("409");
        refused.Metadata["fromVersion"].ToString().Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_resolution_that_names_no_item_is_400_for_a_plan_and_for_an_install_and_nothing_is_applied()
    {
        var (tenant, client, role, next) = await EditedRoleAsync();
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        var resolutions = new Dictionary<string, string> { [$"roles/{role}"] = "overwrite", ["roles/nothing-here"] = "keep" };

        var (planned, plan) = await PlanResolvedAsync(client, next, resolutions);
        var (response, body) = await UpgradeAsync(client, next, token, resolutions, allowDestructive: true);

        planned.StatusCode.Should().Be(HttpStatusCode.BadRequest, plan.ToString());
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("roles/nothing-here").And.Contain("not an item that needs a decision");
        ErrorsOf(plan).Should().ContainSingle();
        (await DescriptionOfAsync(tenant, role)).Should().Be("edited here", "the valid resolution is not applied either");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_resolution_for_an_item_that_needs_no_decision_is_400()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        var resolutions = new Dictionary<string, string> { [$"roles/{role}"] = "overwrite" };
        (await PlanTokenBodyAsync(client, next)).GetProperty("upgrade").GetProperty("items").EnumerateArray().Should()
            .ContainSingle("the control: the role is an item, and the tenant did not edit it").Which.GetProperty("needsResolution").GetBoolean().Should().BeFalse();

        var (response, body) = await UpgradeAsync(client, next, new string('a', 64), resolutions);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("not an item that needs a decision");
        (await DescriptionOfAsync(tenant, role)).Should().Be("first");
    }

    [Fact]
    public async Task A_value_the_item_does_not_take_is_400_overwrite_for_a_removal_and_remove_for_a_change()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = await WatchedTypeAsync(_callers, tenant);
        var (dropped, same, role) = (TestNames.Compact("dropped-"), TestNames.Compact("same-"), TestNames.Compact("Desk "));
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }, workflows: new()
        {
            [dropped] = WorkflowDoc(type, "https://hooks.example.com/dropped"),
            [same] = WorkflowDoc(type, "https://hooks.example.com/same"),
        }));
        await EditWorkflowAsync(_callers, tenant, dropped, w => w.Enabled = false);
        await EditRoleAsync(_callers, tenant, role, r => r.Description = "edited here");
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }, workflows: new() { [same] = WorkflowDoc(type, "https://hooks.example.com/same") });

        var (_, removal) = await PlanResolvedAsync(client, next, new Dictionary<string, string> { [$"workflows/{dropped}"] = "overwrite", [$"roles/{role}"] = "keep" });
        var (_, change) = await PlanResolvedAsync(client, next, new Dictionary<string, string> { [$"workflows/{dropped}"] = "keep", [$"roles/{role}"] = "remove" });

        ErrorsOf(removal).Should().ContainSingle().Which.Should().Contain($"workflows/{dropped}").And.Contain("overwrite").And.Contain("keep or remove");
        ErrorsOf(change).Should().ContainSingle().Which.Should().Contain($"roles/{role}").And.Contain("remove").And.Contain("keep or overwrite");
        (await HasWorkflowAsync(_callers, tenant, dropped)).Should().BeTrue();
    }

    [Fact]
    public async Task A_value_that_is_not_a_choice_is_400_and_never_ignored()
    {
        var (tenant, client, role, next) = await EditedRoleAsync();

        foreach (var value in new[] { "discard", "Keep", string.Empty })
        {
            var (planned, plan) = await PlanResolvedAsync(client, next, new Dictionary<string, string> { [$"roles/{role}"] = value });
            var (response, body) = await UpgradeAsync(client, next, new string('a', 64), new Dictionary<string, string> { [$"roles/{role}"] = value });

            planned.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"'{value}': {plan}");
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"'{value}': {body}");
            body.ToString().Should().Contain("keep, overwrite or remove");
        }

        (await DescriptionOfAsync(tenant, role)).Should().Be("edited here");
    }

    [Fact]
    public async Task A_key_that_is_not_section_slash_key_is_400()
    {
        var (_, client, role, next) = await EditedRoleAsync();

        foreach (var key in new[] { role, $"/{role}", "roles/" })
        {
            var (response, body) = await PlanResolvedAsync(client, next, new Dictionary<string, string> { [key] = "keep" });

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"'{key}': {body}");
            body.ToString().Should().Contain("section/key");
        }
    }

    [Fact]
    public async Task At_most_1000_resolutions_are_read_and_the_1001st_is_400()
    {
        var (tenant, client, role, next) = await EditedRoleAsync();
        Dictionary<string, string> Many(int count) => Enumerable.Range(0, count).ToDictionary(i => $"roles/missing-{i}", _ => "keep");

        var (atLimit, atLimitBody) = await PlanResolvedAsync(client, next, Many(1000));
        var (over, overBody) = await PlanResolvedAsync(client, next, Many(1001));
        var (installOver, installOverBody) = await UpgradeAsync(client, next, new string('a', 64), Many(1001));

        atLimit.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        ErrorsOf(atLimitBody).Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(21, "the problems listed are bounded").And
            .NotContain(e => e.Contains("at most"), "1000 is within the limit, so what is wrong is each key");
        over.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        overBody.ToString().Should().Contain("at most 1000");
        installOver.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        installOverBody.ToString().Should().Contain("at most 1000");
        (await DescriptionOfAsync(tenant, role)).Should().Be("edited here");
    }

    [Fact]
    public async Task Two_spellings_of_one_content_type_key_are_400_and_one_spelling_in_any_case_finds_the_item()
    {
        var (tenant, client) = await NewTenantAsync();
        var name = Mixed("post");
        var lower = name.ToLowerInvariant();
        Dictionary<string, object> File(string version, string display) =>
            Manifest("typed-pack", version, null, ("contentTypes", new Dictionary<string, object> { [name] = TypeDoc(display, "Title") }));
        await InstallAsync(client, File("1.0.0", "Post"));
        var stored = (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == lower, Ct)))!;
        stored.Fields.Add(new FieldDefinition { Name = "Notes", DisplayName = "Notes", Type = "string" });
        await _callers.StoreInTenantAsync(tenant, stored);
        var next = File("1.1.0", "Posts");

        var (_, twice) = await PlanResolvedAsync(client, next, new Dictionary<string, string> { [$"contentTypes/{name}"] = "keep", [$"contentTypes/{lower}"] = "overwrite" });
        var resolutions = new Dictionary<string, string> { [$"contentTypes/{lower}"] = "overwrite" };
        var (response, body) = await PlanThenUpgradeAsync(client, next, resolutions, allowDestructive: true);

        ErrorsOf(twice).Should().ContainSingle().Which.Should().Contain("twice");
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var after = (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == lower, Ct)))!;
        after.DisplayName.Should().Be("Posts");
        after.Fields.Select(f => f.Name).Should().Equal(["Title"], "the field the tenant added goes with the overwrite");
    }

    [Fact]
    public async Task A_plan_asked_for_with_the_resolutions_lists_each_choice_and_has_the_token_the_install_takes()
    {
        var (_, client, role, next) = await EditedRoleAsync();
        var keep = new Dictionary<string, string> { [$"roles/{role}"] = "keep" };
        var overwrite = new Dictionary<string, string> { [$"roles/{role}"] = "overwrite" };

        var plain = await PlanTokenBodyAsync(client, next);
        var kept = await PlanTokenBodyAsync(client, next, keep);
        var replaced = await PlanTokenBodyAsync(client, next, overwrite);

        ItemFor(plain, "roles", role)!.Value.TryGetProperty("resolution", out _).Should().BeFalse("no choice was sent");
        ItemFor(kept, "roles", role)!.Value.GetProperty("resolution").GetString().Should().Be("keep");
        ItemFor(replaced, "roles", role)!.Value.GetProperty("resolution").GetString().Should().Be("overwrite");
        ChangesIn(plain).Should().BeEmpty("the plan without resolutions keeps what the tenant edited, as before");
        ChangesIn(kept).Should().BeEmpty();
        ChangesIn(replaced).Should().Equal([$"roles/{role} change"], "the plan says what the choice adds");
        new[] { TokenOf(plain), TokenOf(kept), TokenOf(replaced) }.Distinct().Should().HaveCount(3, "each choice is a different token");
    }

    [Fact]
    public async Task The_token_of_a_plan_with_one_choice_does_not_install_another_choice()
    {
        var (tenant, client, role, next) = await EditedRoleAsync();
        var keep = new Dictionary<string, string> { [$"roles/{role}"] = "keep" };
        var overwrite = new Dictionary<string, string> { [$"roles/{role}"] = "overwrite" };
        var keepToken = TokenOf(await PlanTokenBodyAsync(client, next, keep));

        var (response, body) = await UpgradeAsync(client, next, keepToken, overwrite);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("expectPlan");
        (await DescriptionOfAsync(tenant, role)).Should().Be("edited here");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await UpgradeAsync(client, next, keepToken, keep)).Response.StatusCode.Should().Be(HttpStatusCode.OK, "the control: the choice the token was made for installs");
    }

    [Fact]
    public async Task The_token_of_a_plan_without_resolutions_does_not_install_a_choice_for_an_item_that_was_kept_in_it()
    {
        var (tenant, client, role, next) = await EditedRoleAsync();
        var keep = new Dictionary<string, string> { [$"roles/{role}"] = "keep" };
        var plainToken = TokenOf(await PlanTokenBodyAsync(client, next));

        var (response, body) = await UpgradeAsync(client, next, plainToken, keep);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task Resolutions_for_a_plan_of_a_package_that_is_not_another_version_are_400()
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var file = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });

        var (response, body) = await PlanResolvedAsync(client, file, new Dictionary<string, string> { [$"roles/{role}"] = "keep" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("resolutions is for planning another version");
        (await PlanResolvedAsync(client, file, new Dictionary<string, string>())).Response.StatusCode.Should().Be(HttpStatusCode.OK, "the control: none given, as before");
    }

    [Fact]
    public async Task Resolutions_for_a_record_that_keeps_no_file_are_400_since_there_is_nothing_to_compare_with()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var first = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, first);
        await DeleteAsync<TenantPackageFile>(_fixture, tenant, TenantPackageFile.SingletonId);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });

        var (response, body) = await PlanResolvedAsync(client, next, new Dictionary<string, string> { [$"roles/{role}"] = "keep" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("Send it as from");
    }
}
