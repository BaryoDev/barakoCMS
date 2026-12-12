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
/// An install of an upgrade that lists a data step answers 409 and applies nothing, because the server does
/// not run data steps yet. A file whose steps the checks refuse is refused alike on plan and install (#1204).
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
    public async Task An_upgrade_with_a_listed_step_answers_409_and_applies_nothing()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        var first = Pack("1.0.0", type, ["Title", "OldName"]);
        await InstallAsync(client, first);
        await SeedAsync(_callers, tenant, type, Entries(3, () => new() { ["Title"] = "t", ["OldName"] = "x" }));
        var next = Pack("1.1.0", type, ["Title", "NewName"], Rename("rename-name", type, "OldName", "NewName"));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var (response, body) = await UpgradeAsync(client, next, token, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.GetProperty("plan").GetProperty("applied").GetBoolean().Should().BeFalse();
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("1 data step(s)").And.Contain("rename-name").And.Contain("does not run data steps yet");
        PackageOf(body).GetProperty("dataSteps").GetInt32().Should().Be(1);
        (await TypesAsync(_callers, tenant)).Should().Contain("OldName").And.NotContain("NewName");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(HashOf(first));
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
        var refused = (await AuditAsync(_callers, tenant, "config.refused")).Should().ContainSingle().Subject;
        refused.Metadata!["status"].ToString().Should().Be("409");
        refused.Metadata["package"].ToString().Should().Be("data-pack");
        refused.Metadata["version"].ToString().Should().Be("1.1.0");
        refused.Metadata["fromVersion"].ToString().Should().Be("1.0.0");
        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before, "the configuration, the entries, the record and the kept file are as they were");
        (await EntriesAsync(_callers, tenant, type)).Should().Contain("\"OldName\":\"x\"").And.NotContain("NewName");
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
    public async Task Two_upgrade_requests_for_one_tenant_with_steps_both_answer_409_and_leave_the_record_alone()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await InstallAsync(client, Pack("1.0.0", type, ["Title", "Level"]));
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low"));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        var row = await RowAsync(_callers, tenant);

        var both = await Task.WhenAll(UpgradeAsync(client, next, token), UpgradeAsync(client, next, token));

        both.Should().HaveCount(2);
        both.Select(r => r.Response.StatusCode).Should().OnlyContain(s => s == HttpStatusCode.Conflict);
        ErrorsOf(both[0].Body).Should().ContainSingle().Which.Should().Contain("does not run data steps yet");
        ErrorsOf(both[1].Body).Should().ContainSingle().Which.Should().Contain("does not run data steps yet");
        var after = await RowAsync(_callers, tenant);
        (after!.Version, after.Hash, after.PreviousVersion, after.UpgradedAt).Should().Be((row!.Version, row.Hash, row.PreviousVersion, row.UpgradedAt));
        (await AuditAsync(_callers, tenant, "config.refused")).Should().HaveCount(2);
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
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
