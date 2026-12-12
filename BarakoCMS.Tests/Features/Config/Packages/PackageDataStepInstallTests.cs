using System.Net;
using barakoCMS.Features.Config.Packages;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageDataStepCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// An install of an upgrade that lists a data step runs it with the configuration, the record and the kept
/// file, and runs it once. A file whose steps the checks refuse is refused alike on plan and install (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageDataStepInstallTests
{
    private readonly ConfigCallers _callers;

    public PackageDataStepInstallTests(IntegrationTestFixture fixture) => _callers = new ConfigCallers(fixture);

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

    [Fact]
    public async Task An_upgrade_with_a_listed_step_runs_it_and_commits_the_configuration_the_entries_and_the_record_together()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await InstallAsync(client, Pack("1.0.0", type, ["Title", "OldName"]));
        await SeedAsync(_callers, tenant, type, Entries(3, () => new() { ["Title"] = "t", ["OldName"] = "x" }));
        var next = Pack("1.1.0", type, ["Title", "NewName"], Rename("rename-name", type, "OldName", "NewName"));

        var (response, body) = await PlanThenUpgradeAsync(client, next, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("plan").GetProperty("applied").GetBoolean().Should().BeTrue();
        PackageOf(body).GetProperty("dataSteps").GetInt32().Should().Be(1);
        (await TypesAsync(_callers, tenant)).Should().Contain("NewName").And.NotContain("OldName");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.1.0");
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(HashOf(next));
        var entries = await EntryListAsync(_callers, tenant, type);
        entries.Should().HaveCount(3);
        entries.Should().OnlyContain(e => e.Data.ContainsKey("NewName") && !e.Data.ContainsKey("OldName"));
        entries.Select(e => e.Data["NewName"].ToString()).Should().OnlyContain(v => v == "x");
        var upgraded = (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle().Subject;
        upgraded.Metadata!["dataSteps"].ToString().Should().Be("1");
        upgraded.Metadata["entriesChanged"].ToString().Should().Be("3");
        (await AuditAsync(_callers, tenant, "config.refused")).Should().BeEmpty();
    }

    [Fact]
    public async Task An_upgrade_whose_steps_the_installed_file_already_holds_installs_as_before()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await InstallAsync(client, Pack("1.0.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low")));
        await SeedAsync(_callers, tenant, type, Entries(2, () => new() { ["Title"] = "t" }));
        var entries = await EntriesAsync(_callers, tenant, type);
        var next = Pack("1.1.0", type, ["Title", "Level", "Extra"], Default("set-level", type, "Level", "low"));

        var (response, body) = await PlanThenUpgradeAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("plan").GetProperty("applied").GetBoolean().Should().BeTrue();
        PackageOf(body).GetProperty("dataSteps").GetInt32().Should().Be(1);
        UpgradeOf(body).GetProperty("dataSteps").GetArrayLength().Should().Be(0);
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.1.0");
        (await TypesAsync(_callers, tenant)).Should().Contain("Extra");
        (await EntriesAsync(_callers, tenant, type)).Should().Be(entries);
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle();
    }

    [Fact]
    public async Task Two_upgrade_requests_for_one_tenant_with_steps_rewrite_each_entry_once()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await InstallAsync(client, Pack("1.0.0", type, ["Title", "Level"]));
        await SeedAsync(_callers, tenant, type, Entries(3, () => new() { ["Title"] = "t" }));
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low"));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));

        var both = await Task.WhenAll(UpgradeAsync(client, next, token), UpgradeAsync(client, next, token));

        both.Should().HaveCount(2);
        both.Select(r => r.Response.StatusCode).Should().OnlyContain(s => s == HttpStatusCode.OK || s == HttpStatusCode.Conflict);
        both.Select(r => r.Response.StatusCode).Should().Contain(HttpStatusCode.OK);
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.1.0");
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(1, 1, 1);
        (await EntryListAsync(_callers, tenant, type)).Should().HaveCount(3).And.OnlyContain(e => e.Data["Level"].ToString() == "low");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_file_with_a_step_the_checks_refuse_is_refused_alike_on_plan_and_install()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        var bad = Pack("1.0.0", type, ["Title", "Level"], Rename("rename-name", type, "OldName", "Missing"), Default("set-level", "nowhere", "Level", "low"));

        var (planned, plan) = await PackagePlanAsync(client, bad);
        var (installed, body) = await PackageInstallAsync(client, bad, HashOf(bad));

        planned.StatusCode.Should().Be(HttpStatusCode.BadRequest, plan.ToString());
        installed.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().HaveCount(2).And.Equal(ErrorsOf(plan));
        ErrorsOf(body).Should().Contain(e => e.Contains("'rename-name'")).And.Contain(e => e.Contains("'set-level'"));
        (await RowAsync(_callers, tenant)).Should().BeNull();
        (await TypesAsync(_callers, tenant)).Should().NotContain(type);
        (await AuditAsync(_callers, tenant, "config.refused")).Should().ContainSingle().Which.Metadata!["status"].ToString().Should().Be("400");
    }

    [Fact]
    public async Task An_upgrade_whose_listed_rename_moves_values_out_of_a_field_that_is_not_Public_is_refused_with_400()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await InstallAsync(client, PackWithHidden("1.0.0", type, "OldName", ["Title", "OldName"]));
        var next = Pack("1.1.0", type, ["Title", "NewName"], Rename("rename-name", type, "OldName", "NewName"));

        var (response, body) = await UpgradeAsync(client, next, "0000000000000000000000000000000000000000000000000000000000000000", allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("'rename-name'").And.Contain("is Hidden in the installed file");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await AuditAsync(_callers, tenant, "config.refused")).Should().ContainSingle();
    }
}
