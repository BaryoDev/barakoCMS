using System.Net;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// What the caller of an upgrade needs: read and write for every section of the installed file and the
/// new file, checked before the tenant is read, with the refusal recorded and nothing applied (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageUpgradeAccessTests
{
    private readonly ConfigCallers _callers;
    private readonly InstallHarness _harness;

    public PackageUpgradeAccessTests(IntegrationTestFixture fixture)
    {
        _callers = new ConfigCallers(fixture);
        _harness = new InstallHarness(fixture, _callers);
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

    /// <summary>Version 1.0.0 holds a role and a connector, and 1.1.0 changes the role and has no connectors section.</summary>
    private static (Dictionary<string, object> First, Dictionary<string, object> Next) Files(string role, string connector) => (
        Manifest("access-pack", "1.0.0", null,
            ("roles", new Dictionary<string, object> { [role] = RoleDoc("first") }),
            ("connectors", new Dictionary<string, object> { [connector] = ConnectorDoc("https://out.example.com") })),
        Manifest("access-pack", "1.1.0", null,
            ("roles", new Dictionary<string, object> { [role] = RoleDoc("second") })));

    [Fact]
    public async Task A_caller_who_may_read_and_not_write_a_section_only_the_installed_file_names_is_refused_with_403_and_the_plan_is_not()
    {
        var (tenant, admin) = await NewTenantAsync();
        var (role, connector) = (TestNames.Compact("Desk "), TestNames.Slug("out"));
        var (first, next) = Files(role, connector);
        await InstallAsync(admin, first);
        var token = TokenOf(await PlanTokenBodyAsync(admin, next));
        var readsOnly = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig, SystemCapabilities.ManageRoles, SystemCapabilities.ViewConnectors)]);
        (await PlanResolvedAsync(readsOnly, next, null)).Response.StatusCode.Should().Be(HttpStatusCode.OK, "the control: a caller who reads every section gets the plan");

        var (response, body) = await UpgradeAsync(readsOnly, next, token);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body.ToString());
        body.GetProperty("plan").GetProperty("refusals").EnumerateArray().Select(r => r.GetString()!).Should().ContainSingle()
            .Which.Should().Contain("'connectors' section").And.Contain(SystemCapabilities.ManageConnectors);
        (await RoleAsync(_callers, tenant, role)).Description.Should().Be("first");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        var refused = (await AuditAsync(_callers, tenant, "config.refused")).Single();
        refused.Metadata!["status"].ToString().Should().Be("403");
        refused.Metadata["refusals"].ToString().Should().Be("1");
    }

    [Fact]
    public async Task A_caller_who_may_not_read_a_section_only_the_installed_file_names_is_refused_with_403()
    {
        var (tenant, admin) = await NewTenantAsync();
        var (role, connector) = (TestNames.Compact("Desk "), TestNames.Slug("out"));
        var (first, next) = Files(role, connector);
        await InstallAsync(admin, first);
        var token = TokenOf(await PlanTokenBodyAsync(admin, next));
        var noConnectors = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig, SystemCapabilities.ManageRoles)]);

        var (response, body) = await UpgradeAsync(noConnectors, next, token);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body.ToString());
        var refusals = body.GetProperty("plan").GetProperty("refusals").EnumerateArray().Select(r => r.GetString()!).ToList();
        refusals.Should().Contain(r => r.Contains("'connectors' section") && r.Contains(SystemCapabilities.ViewConnectors));
        (await RoleAsync(_callers, tenant, role)).Description.Should().Be("first");
    }

    [Fact]
    public async Task A_refused_caller_reads_nothing_of_the_tenant_and_the_same_caller_with_the_capability_does()
    {
        var (tenant, admin) = await NewTenantAsync();
        var (role, connector) = (TestNames.Compact("Desk "), TestNames.Slug("out"));
        var (first, next) = Files(role, connector);
        await InstallAsync(admin, first);
        var options = new UpgradeOptions { ExpectPlan = TokenOf(await PlanTokenBodyAsync(admin, next)) };
        InstallHarness.CountingRunner? refusedRuns = null, allowedRuns = null;

        var refused = await _harness.InstallAsync(tenant, next, options, inner => refusedRuns = new InstallHarness.CountingRunner(inner), denied: SystemCapabilities.ManageConnectors);
        var allowed = await _harness.InstallAsync(tenant, next, options, inner => allowedRuns = new InstallHarness.CountingRunner(inner));

        refused.StatusCode.Should().Be(403, System.Text.Json.JsonSerializer.Serialize(refused.Body));
        refused.Body.Plan.Refusals.Should().ContainSingle().Which.Should().Contain("'connectors' section");
        refusedRuns!.Runs.Should().Be(0, "the caller may not write the connectors, so no document of the tenant is read before the refusal");
        allowed.StatusCode.Should().Be(200, System.Text.Json.JsonSerializer.Serialize(allowed.Body));
        allowedRuns!.Runs.Should().BeGreaterThan(0, "the control: an upgrade the caller may make reads the tenant through the runner");
        (await RoleAsync(_callers, tenant, role)).Description.Should().Be("second");
    }
}
