using System.Net;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// An upgrade that races another write to the record, or fails after it staged, leaves the tenant as it
/// was: the configuration, the record and the kept file commit together or not at all (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageUpgradeRaceTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;
    private readonly InstallHarness _harness;

    public PackageUpgradeRaceTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
        _harness = new InstallHarness(fixture, _callers);
    }

    private static async Task InstallAsync(HttpClient client, object document)
    {
        var (response, body) = await PlanThenInstallAsync(client, document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
    }

    /// <summary>A tenant that runs 1.0.0 with one role, the 1.1.0 file that changes it, and a token for that file.</summary>
    private async Task<(string Tenant, HttpClient Client, string Role, Dictionary<string, object> First, Dictionary<string, object> Next, string Token)> ReadyAsync()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var role = TestNames.Compact("Desk ");
        var first = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, first);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        return (tenant, client, role, first, next, TokenOf(await PlanTokenBodyAsync(client, next)));
    }

    /// <summary>The work the first run of the runner starts with, and not the runs after it.</summary>
    private static Func<Task> Once(Func<Task> work)
    {
        var done = false;
        return async () =>
        {
            if (!done)
            {
                done = true;
                await work();
            }
        };
    }

    [Fact]
    public async Task An_upgrade_whose_record_was_replaced_by_another_upgrade_before_it_commits_answers_409_and_applies_nothing()
    {
        var (tenant, _, role, first, next, token) = await ReadyAsync();
        var theirs = new TenantPackage
        {
            Name = "upgrade-pack", Version = "1.0.5", Hash = new string('b', 64), InstalledAt = DateTime.UtcNow, PreviousVersion = "1.0.0", UpgradedAt = DateTime.UtcNow,
        };

        var result = await _harness.InstallAsync(
            tenant, next, new UpgradeOptions { ExpectPlan = token },
            inner => new InstallHarness.BeforeRunner(inner, Once(() => _callers.StoreInTenantAsync(tenant, theirs))));

        result.StatusCode.Should().Be(409, System.Text.Json.JsonSerializer.Serialize(result.Body));
        result.Body.Plan.Errors.Should().ContainSingle().Which.Should().Contain("Plan again");
        (await RoleAsync(_callers, tenant, role)).Description.Should().Be("first", "the role was staged in the transaction the lost race rolled back");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.5", "the record that won stays");
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(HashOf(first), "the file was staged in the same transaction");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
        (await AuditAsync(_callers, tenant, "config.refused")).Single().Metadata!["status"].ToString().Should().Be("409");
    }

    [Fact]
    public async Task An_upgrade_whose_record_was_deleted_before_it_commits_answers_409_and_does_not_write_the_record_back()
    {
        var (tenant, _, role, first, next, token) = await ReadyAsync();

        var result = await _harness.InstallAsync(
            tenant, next, new UpgradeOptions { ExpectPlan = token },
            inner => new InstallHarness.BeforeRunner(inner, Once(() => DeleteAsync<TenantPackage>(_fixture, tenant, TenantPackage.SingletonId))));

        result.StatusCode.Should().Be(409, System.Text.Json.JsonSerializer.Serialize(result.Body));
        result.Body.Plan.Errors.Should().ContainSingle().Which.Should().Contain("Plan again");
        (await RoleAsync(_callers, tenant, role)).Description.Should().Be("first");
        (await RowAsync(_callers, tenant)).Should().BeNull("the delete won, and the upgrade does not bring the record back");
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(HashOf(first));
    }

    [Fact]
    public async Task Two_upgrades_of_one_tenant_at_once_apply_one_and_refuse_the_other_with_nothing_half_applied()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var (role, other) = (TestNames.Compact("Desk "), TestNames.Compact("Other "));
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var one = Pack("1.1.0", roles: new() { [role] = RoleDoc("one") });
        var two = Pack("1.1.0", roles: new() { [role] = RoleDoc("two"), [other] = RoleDoc("added by two") });
        var tokens = new[] { TokenOf(await PlanTokenBodyAsync(client, one)), TokenOf(await PlanTokenBodyAsync(client, two)) };

        var results = await Task.WhenAll(UpgradeAsync(client, one, tokens[0]), UpgradeAsync(client, two, tokens[1]));

        results.Select(r => (int)r.Response.StatusCode).Order().Should().Equal(new[] { 200, 409 }, string.Join(" ", results.Select(r => r.Body.ToString())));
        var winner = results[0].Response.StatusCode == HttpStatusCode.OK ? 0 : 1;
        var row = (await RowAsync(_callers, tenant))!;
        row.Version.Should().Be("1.1.0");
        row.Hash.Should().Be(HashOf(winner == 0 ? one : two));
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(row.Hash, "the file is the one the record names");
        (await RoleAsync(_callers, tenant, role)).Description.Should().Be(winner == 0 ? "one" : "two");
        (await _callers.InTenantAsync(null, s => Marten.QueryableExtensions.AnyAsync(s.Query<Role>().Where(r => r.Name == other && r.TenantSlug == tenant), Ct)))
            .Should().Be(winner == 1, "a role only the second file adds is there only when the second file won");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_section_that_fails_while_the_upgrade_applies_leaves_the_configuration_the_record_and_the_file_as_they_were()
    {
        var host = LateFailingHost();
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant, host);
        var role = TestNames.Compact("Desk ");
        var first = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, first);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        next[LateFailingProvider.Name] = new Dictionary<string, object> { ["x"] = new { } };
        var control = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        (await PlanTokenBodyAsync(client, control)).GetProperty("upgrade").GetProperty("items").GetArrayLength().Should().BeGreaterThan(0, "the control: the file without the failing section is an upgrade");
        var plan = await PlanTokenBodyAsync(client, next);

        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.GetProperty("plan").GetProperty("sections").EnumerateArray()
            .Single(s => s.GetProperty("section").GetString() == LateFailingProvider.Name)
            .GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(LateFailingProvider.Failure);
        (await RoleAsync(_callers, tenant, role)).Description.Should().Be("first", "the role was staged before the late failure and is rolled back");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(HashOf(first));
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
    }

    // One derived host for the class: each WithWebHostBuilder call builds another server on the shared database.
    private static readonly Lock Gate = new();
    private static WebApplicationFactory<Program>? _lateFailing;

    private WebApplicationFactory<Program> LateFailingHost()
    {
        lock (Gate)
        {
            return _lateFailing ??= _fixture.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddScoped<IConfigProvider, LateFailingProvider>()));
        }
    }

    /// <summary>A section that runs after every core one, plans a change and fails to apply it.</summary>
    private sealed class LateFailingProvider : IConfigProvider
    {
        public const string Name = "zzlate";

        public const string Failure = "This section could not be applied.";

        public string Section => Name;

        public int Order => 900;

        public string ReadCapability => SystemCapabilities.ManageConfig;

        public string WriteCapability => SystemCapabilities.ManageConfig;

        public Task<ConfigSectionExport?> ExportAsync(ConfigCaller caller, CancellationToken cancellationToken) =>
            Task.FromResult<ConfigSectionExport?>(null);

        public Task<ConfigSectionPlan> PlanAsync(
            IReadOnlyDictionary<string, System.Text.Json.JsonElement> desired, ConfigCaller caller, CancellationToken cancellationToken) =>
            Task.FromResult(new ConfigSectionPlan
            {
                Section = Name,
                Changes = [.. desired.Keys.Select(k => new ConfigChange { Key = k, Kind = ConfigChangeKind.Create, Summary = $"create {k}", Desired = desired[k] })],
            });

        public Task<IReadOnlyList<string>> ApplyAsync(ConfigSectionPlan plan, ConfigCaller caller, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([Failure]);
    }
}
