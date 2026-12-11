using System.Net;
using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// An install that asks for an upgrade of the installed package: what it applies, what it records
/// (the row, the kept file and the audit entry), and every status it answers (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageUpgradeInstallTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageUpgradeInstallTests(IntegrationTestFixture fixture)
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

    [Fact]
    public async Task An_upgrade_with_nothing_to_decide_applies_what_the_new_file_changes_and_adds()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var added = TestNames.Compact("Added ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second"), [added] = RoleDoc("new") });

        var (response, body) = await PlanThenUpgradeAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("plan").GetProperty("applied").GetBoolean().Should().BeTrue();
        body.GetProperty("package").GetProperty("state").GetString().Should().Be("other-version", "the state is what the tenant held before the call");
        ChangesIn(body).Should().BeEquivalentTo([$"roles/{role} change", $"roles/{added} create"]);
        (await DescriptionOfAsync(tenant, role)).Should().Be("second");
        (await DescriptionOfAsync(tenant, added)).Should().Be("new");
    }

    [Fact]
    public async Task An_upgrade_whose_plan_is_empty_still_records_the_new_version()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.0.1", roles: new() { [role] = RoleDoc("first") });

        var (response, body) = await PlanThenUpgradeAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("plan").GetProperty("applied").GetBoolean().Should().BeTrue();
        ChangesIn(body).Should().BeEmpty("the new file changes nothing the tenant holds");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.1");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle();
    }

    [Fact]
    public async Task The_record_is_updated_in_place_with_the_first_installs_fields_kept_and_the_upgrade_fields_added()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var type = TestNames.Compact("post");
        var first = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, first);
        var before = (await RowAsync(_callers, tenant))!;
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        next["contentTypes"] = new Dictionary<string, object> { [type] = TypeDoc("Post", "Title") };
        var header = (Dictionary<string, object>)next["package"];
        header["title"] = "Blog starter two";
        header["requires"] = new { core = ">=1.0.0" };

        var (response, body) = await PlanThenUpgradeAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var row = (await RowAsync(_callers, tenant))!;
        row.Name.Should().Be(before.Name);
        row.Version.Should().Be("1.1.0");
        row.Hash.Should().Be(HashOf(next));
        row.Title.Should().Be("Blog starter two");
        row.Requires.Core.Should().Be(">=1.0.0");
        row.CoreVersionAtInstall.Should().NotBeNullOrEmpty();
        row.Sections.Should().Equal("contentTypes", "roles");
        row.PreviousVersion.Should().Be("1.0.0");
        row.UpgradedAt.Should().NotBeNull();
        row.UpgradedById.Should().NotBeNull().And.Be(before.InstalledById);
        row.UpgradedBy.Should().NotBeNullOrEmpty();
        row.InstalledAt.Should().Be(before.InstalledAt, "the first install's time stays");
        row.InstalledById.Should().Be(before.InstalledById);
        row.InstalledBy.Should().Be(before.InstalledBy);
        row.Id.Should().Be(before.Id, "the row is updated, not replaced");

        var installed = (await InstalledAsync(client))!.Value;
        installed.GetProperty("version").GetString().Should().Be("1.1.0");
        installed.GetProperty("previousVersion").GetString().Should().Be("1.0.0");
        installed.GetProperty("upgradedAt").ValueKind.Should().Be(JsonValueKind.String);
        installed.GetProperty("upgradedBy").GetString().Should().Be(row.UpgradedBy);
        installed.GetProperty("hasBaseline").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_record_that_was_never_upgraded_has_no_upgrade_fields()
    {
        var (tenant, client) = await NewTenantAsync();
        await InstallAsync(client, Pack("1.0.0", roles: new() { [TestNames.Compact("Desk ")] = RoleDoc("first") }));

        var installed = (await InstalledAsync(client))!.Value;

        installed.GetProperty("previousVersion").ValueKind.Should().Be(JsonValueKind.Null);
        installed.GetProperty("upgradedAt").ValueKind.Should().Be(JsonValueKind.Null);
        installed.GetProperty("upgradedBy").ValueKind.Should().Be(JsonValueKind.Null);
        (await RowAsync(_callers, tenant))!.PreviousVersion.Should().BeNull();
    }

    [Fact]
    public async Task The_kept_file_becomes_the_new_file_in_the_same_transaction()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });

        var (response, body) = await PlanThenUpgradeAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var file = (await FileAsync(_callers, tenant))!;
        file.Sha256.Should().Be(HashOf(next));
        file.Json.Should().Be(CanonicalOf(next));
    }

    [Fact]
    public async Task The_next_upgrade_is_compared_with_the_file_the_last_one_installed()
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        (await PlanThenUpgradeAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }))).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await PlanUpgradeAsync(client, Pack("1.2.0", roles: new() { [role] = RoleDoc("third") }));

        UpgradeOf(body).GetProperty("baseline").GetString().Should().Be("recorded");
        UpgradeOf(body).GetProperty("fromVersion").GetString().Should().Be("1.1.0");
        var item = ItemFor(body, "roles", role)!.Value;
        Outcome(item).Should().Be("changed", "the tenant holds what 1.1.0 installed, so it is not an edit");
        item.GetProperty("changedSinceInstall").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task The_same_upgrade_request_again_is_the_no_op_200_and_writes_nothing()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        var (planned, plan) = await PlanResolvedAsync(client, next, null);
        planned.StatusCode.Should().Be(HttpStatusCode.OK);
        var token = TokenOf(plan);
        (await UpgradeAsync(client, next, token)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var upgraded = (await AuditAsync(_callers, tenant, "package.upgraded")).Count;
        var applied = (await AuditAsync(_callers, tenant, "config.applied")).Count;
        var row = (await RowAsync(_callers, tenant))!;
        upgraded.Should().Be(1);

        var (response, body) = await UpgradeAsync(client, next, token);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("package").GetProperty("state").GetString().Should().Be("same");
        body.GetProperty("plan").GetProperty("applied").GetBoolean().Should().BeFalse();
        (await AuditAsync(_callers, tenant, "package.upgraded")).Count.Should().Be(upgraded);
        (await AuditAsync(_callers, tenant, "config.applied")).Count.Should().Be(applied);
        (await RowAsync(_callers, tenant))!.UpgradedAt.Should().Be(row.UpgradedAt);
    }

    [Fact]
    public async Task An_install_without_upgrade_for_another_version_still_answers_409_and_applies_nothing()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        (await PlanTokenBodyAsync(client, next)).GetProperty("upgrade").GetProperty("items").GetArrayLength().Should().BeGreaterThan(0, "the control: this file upgrades when asked");

        var (response, body) = await PlanThenInstallAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.GetProperty("package").GetProperty("state").GetString().Should().Be("other-version");
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("1.0.0").And.Contain("1.1.0").And.Contain("the plan says whether it can be installed as an upgrade");
        (await DescriptionOfAsync(tenant, role)).Should().Be("first");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
    }

    [Fact]
    public async Task An_upgrade_for_a_tenant_that_runs_no_package_answers_409_and_installs_nothing()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var file = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });

        var (response, body) = await UpgradeAsync(client, file, new string('a', 64));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("runs none");
        (await RowAsync(_callers, tenant)).Should().BeNull();
        (await InstalledAsync(client)).Should().BeNull();
    }

    [Fact]
    public async Task Another_package_with_an_upgrade_object_answers_the_409_it_always_did()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var other = Pack("2.0.0", roles: new() { [role] = RoleDoc("second") }, name: "other-pack");

        var (response, body) = await UpgradeAsync(client, other, new string('a', 64));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.GetProperty("package").GetProperty("state").GetString().Should().Be("other-package");
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("a tenant runs one");
        (await DescriptionOfAsync(tenant, role)).Should().Be("first");
    }

    [Fact]
    public async Task A_downgrade_answers_409_names_both_versions_and_applies_nothing()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var first = Pack("2.0.0", roles: new() { [role] = RoleDoc("newer") });
        await InstallAsync(client, first);
        var older = Pack("1.0.0", roles: new() { [role] = RoleDoc("older") });
        var plan = await PlanTokenBodyAsync(client, older);
        UpgradeOf(plan).GetProperty("direction").GetString().Should().Be("downgrade", "the control: the plan of an older file is answered, as a downgrade");

        var (response, body) = await UpgradeAsync(client, older, TokenOf(plan));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("downgrade").And.Contain("2.0.0").And.Contain("1.0.0");
        (await DescriptionOfAsync(tenant, role)).Should().Be("newer");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("2.0.0");
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(HashOf(first));
        var refused = (await AuditAsync(_callers, tenant, "config.refused")).Single();
        refused.Metadata!["status"].ToString().Should().Be("409");
        refused.Metadata["package"].ToString().Should().Be("upgrade-pack");
        refused.Metadata["version"].ToString().Should().Be("1.0.0");
        refused.Metadata["fromVersion"].ToString().Should().Be("2.0.0");
        refused.Metadata["hash"].ToString().Should().Be(HashOf(older));
    }

    [Fact]
    public async Task A_record_that_keeps_no_file_needs_the_installed_file_as_upgrade_from_and_upgrades_with_it()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var first = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, first);
        await DeleteAsync<TenantPackageFile>(_fixture, tenant, TenantPackageFile.SingletonId);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });

        var (without, withoutBody) = await UpgradeAsync(client, next, new string('a', 64));

        without.StatusCode.Should().Be(HttpStatusCode.Conflict, withoutBody.ToString());
        ErrorsOf(withoutBody).Should().ContainSingle().Which.Should().Contain("upgrade.from");
        (await DescriptionOfAsync(tenant, role)).Should().Be("first");

        var (planned, plan) = await PlanFromAsync(client, next, first);
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan), from: first);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await DescriptionOfAsync(tenant, role)).Should().Be("second");
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(HashOf(next), "the upgrade leaves the tenant with a baseline");
    }

    [Fact]
    public async Task A_file_that_is_not_the_installed_one_as_upgrade_from_is_400_and_applies_nothing()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        await DeleteAsync<TenantPackageFile>(_fixture, tenant, TenantPackageFile.SingletonId);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        var notIt = Pack("1.0.0", roles: new() { [role] = RoleDoc("another first") });

        var (response, body) = await UpgradeAsync(client, next, new string('a', 64), from: notIt);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("upgrade.from is not the file this tenant installed");
        (await DescriptionOfAsync(tenant, role)).Should().Be("first");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_new_file_whose_requirement_is_not_met_is_refused_with_400_and_recorded()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var needy = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        ((Dictionary<string, object>)needy["package"])["requires"] = new { core = ">=999.0.0" };

        var (response, body) = await UpgradeAsync(client, needy, new string('a', 64));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().NotBeEmpty();
        (await DescriptionOfAsync(tenant, role)).Should().Be("first");
        var refused = (await AuditAsync(_callers, tenant, "config.refused")).Single();
        refused.Metadata!["status"].ToString().Should().Be("400");
        refused.Metadata["fromVersion"].ToString().Should().Be("1.0.0");
    }

    [Fact]
    public async Task An_upgrade_without_expectPlan_or_with_one_that_is_not_a_token_is_400()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });

        foreach (var expectPlan in new string?[] { null, string.Empty, "not-a-token", new string('g', 64), new string('a', 63) })
        {
            var (response, body) = await UpgradeAsync(client, next, expectPlan);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"expectPlan '{expectPlan}': {body}");
            body.ToString().Should().Contain("expectPlan");
        }

        (await DescriptionOfAsync(tenant, role)).Should().Be("first");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_token_in_upper_case_is_accepted()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        var token = TokenOf(await PlanTokenBodyAsync(client, next));

        var (response, body) = await UpgradeAsync(client, next, token.ToUpperInvariant());

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await DescriptionOfAsync(tenant, role)).Should().Be("second");
    }

    [Fact]
    public async Task The_audit_entry_carries_both_versions_the_counts_and_nothing_of_the_file()
    {
        var (tenant, client) = await NewTenantAsync();
        const string marker = "marker-text-that-must-not-be-logged";
        var (changed, created, overwritten, kept, untouched) = (
            TestNames.Compact("Aa "), TestNames.Compact("Nn "), TestNames.Compact("Oo "), TestNames.Compact("Kk "), TestNames.Compact("Tt "));
        Dictionary<string, object> File(string version, string tag) => Pack(version, roles: new()
        {
            [changed] = RoleDoc(tag + marker),
            [overwritten] = RoleDoc(tag + marker),
            [kept] = RoleDoc(tag + marker),
            [untouched] = RoleDoc("steady"),
        });
        var first = File("1.0.0", "first ");
        await InstallAsync(client, first);
        await EditRoleAsync(_callers, tenant, overwritten, r => r.Description = "edited o");
        await EditRoleAsync(_callers, tenant, kept, r => r.Description = "edited k");
        var next = File("1.1.0", "second ");
        ((Dictionary<string, object>)next["roles"])[created] = RoleDoc("new " + marker);
        var resolutions = new Dictionary<string, string> { [$"roles/{overwritten}"] = "overwrite", [$"roles/{kept}"] = "keep" };

        var (response, body) = await PlanThenUpgradeAsync(client, next, resolutions);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var entry = (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle().Which;
        var metadata = entry.Metadata!;
        metadata["name"].ToString().Should().Be("upgrade-pack");
        metadata["fromVersion"].ToString().Should().Be("1.0.0");
        metadata["toVersion"].ToString().Should().Be("1.1.0");
        metadata["fromHash"].ToString().Should().Be(HashOf(first));
        metadata["hash"].ToString().Should().Be(HashOf(next));
        metadata["created"].ToString().Should().Be("1");
        metadata["changed"].ToString().Should().Be("2", "the unedited change and the overwrite");
        metadata["removed"].ToString().Should().Be("0");
        metadata["overwritten"].ToString().Should().Be("1");
        metadata["kept"].ToString().Should().Be("2", "the role the file leaves as it is, and the one a resolution kept");
        metadata["resolutions"].ToString().Should().Be("2");
        metadata["destructive"].ToString().Should().Be("0");
        entry.ActorUserId.Should().NotBeNull();
        var all = await Task.WhenAll(new[] { "package.upgraded", "config.applied", "config.refused", "package.installed" }.Select(a => AuditAsync(_callers, tenant, a)));
        all.SelectMany(e => e).Select(e => JsonSerializer.Serialize(e.Metadata)).Should().NotContain(m => m.Contains(marker), "no audit entry carries the file");
    }
}
