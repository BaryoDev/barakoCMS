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

    /// <summary>
    /// A tenant that runs 1.0.0 with two roles, the 1.1.0 file that changes the first, and a token for that file.
    /// The second role is one the upgrade never touches, for another writer to change.
    /// </summary>
    private async Task<Ready> ReadyAsync(HttpClient? withClient = null, string? tenantName = null)
    {
        var tenant = tenantName ?? await _callers.TenantAsync();
        var client = withClient ?? await _callers.SuperAdminAsync(tenant);
        var (role, other) = (TestNames.Compact("Desk "), TestNames.Compact("Other "));
        var first = Pack("1.0.0", roles: new() { [role] = RoleDoc("first"), [other] = RoleDoc("mine") });
        await InstallAsync(client, first);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second"), [other] = RoleDoc("mine") });
        return new Ready(tenant, client, role, other, first, next, TokenOf(await PlanTokenBodyAsync(client, next)));
    }

    private sealed record Ready(
        string Tenant, HttpClient Client, string Role, string Other, Dictionary<string, object> First, Dictionary<string, object> Next, string Token);

    /// <summary>
    /// What another upgrade of the tenant leaves behind when it commits: the record at another version and
    /// hash, the kept file to match, and a change to a role this upgrade does not touch. The record is
    /// loaded first, so the write carries the version the store checks.
    /// </summary>
    private async Task<string> AnotherUpgradeCommitsAsync(Ready ready)
    {
        var hash = new string('b', 64);
        var store = _fixture.Services.GetRequiredService<Marten.IDocumentStore>();
        await using (var session = store.LightweightSession(ready.Tenant))
        {
            var row = await session.LoadAsync<TenantPackage>(TenantPackage.SingletonId, Ct);
            row!.Version = "1.0.5";
            row.Hash = hash;
            row.PreviousVersion = "1.0.0";
            row.UpgradedAt = DateTime.UtcNow;
            session.Store(row);
            session.Store(new TenantPackageFile { Json = "{\"theirs\":true}", Sha256 = hash });
            await session.SaveChangesAsync(Ct);
        }

        await EditRoleAsync(_callers, ready.Tenant, ready.Other, r => r.Description = "theirs");
        return hash;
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
    public async Task A_record_replaced_after_the_plan_was_read_and_before_the_transaction_answers_409_and_applies_nothing()
    {
        var ready = await ReadyAsync();

        var result = await _harness.InstallAsync(
            ready.Tenant, ready.Next, new UpgradeOptions { ExpectPlan = ready.Token },
            inner => new InstallHarness.BeforeRunner(inner, Once(() => AnotherUpgradeCommitsAsync(ready))));

        result.StatusCode.Should().Be(409, System.Text.Json.JsonSerializer.Serialize(result.Body));
        result.Body.Plan.Errors.Should().ContainSingle().Which.Should().Contain("Plan again");
        (await RoleAsync(_callers, ready.Tenant, ready.Role)).Description.Should().Be("first");
        (await RowAsync(_callers, ready.Tenant))!.Version.Should().Be("1.0.5", "the record that won stays");
        (await AuditAsync(_callers, ready.Tenant, "package.upgraded")).Should().BeEmpty();
        (await AuditAsync(_callers, ready.Tenant, "config.refused")).Single().Metadata!["status"].ToString().Should().Be("409");
    }

    [Fact]
    public async Task A_record_deleted_after_the_plan_was_read_and_before_the_transaction_answers_409_and_is_not_written_back()
    {
        var ready = await ReadyAsync();

        var result = await _harness.InstallAsync(
            ready.Tenant, ready.Next, new UpgradeOptions { ExpectPlan = ready.Token },
            inner => new InstallHarness.BeforeRunner(inner, Once(() => DeleteAsync<TenantPackage>(_fixture, ready.Tenant, TenantPackage.SingletonId))));

        result.StatusCode.Should().Be(409, System.Text.Json.JsonSerializer.Serialize(result.Body));
        result.Body.Plan.Errors.Should().ContainSingle().Which.Should().Contain("Plan again");
        (await RoleAsync(_callers, ready.Tenant, ready.Role)).Description.Should().Be("first");
        (await RowAsync(_callers, ready.Tenant)).Should().BeNull("the delete won, and the upgrade does not bring the record back");
    }

    [Fact]
    public async Task Another_upgrade_that_commits_between_this_ones_load_of_the_record_and_its_save_makes_this_one_answer_409_and_apply_nothing()
    {
        var window = SaveWindow.Host(_fixture);
        var tenant = await _callers.TenantAsync();
        var ready = await ReadyAsync(await _callers.SuperAdminAsync(tenant, window.Factory), tenant);
        string? theirHash = null;
        window.Arm(tenant, async () => theirHash = await AnotherUpgradeCommitsAsync(ready));

        var (response, body) = await UpgradeAsync(ready.Client, ready.Next, ready.Token);

        window.Fired.Should().BeTrue("the control: the other writer committed in the window, with the record already loaded and the changes pending");
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("Plan again");
        (await RoleAsync(_callers, tenant, ready.Role)).Description.Should().Be("first", "this upgrade's change rolled back with its record");
        (await RoleAsync(_callers, tenant, ready.Other)).Description.Should().Be("theirs", "the other writer's change stays");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.5", "the record is the other writer's");
        (await FileAsync(_callers, tenant))!.Sha256.Should().Be(theirHash, "the kept file is the other writer's");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
        (await AuditAsync(_callers, tenant, "config.refused")).Single().Metadata!["status"].ToString().Should().Be("409");
    }

    [Fact]
    public async Task A_delete_of_the_record_between_this_ones_load_of_it_and_its_save_makes_this_one_answer_409_and_apply_nothing()
    {
        var window = SaveWindow.Host(_fixture);
        var tenant = await _callers.TenantAsync();
        var ready = await ReadyAsync(await _callers.SuperAdminAsync(tenant, window.Factory), tenant);
        window.Arm(tenant, async () =>
        {
            await DeleteAsync<TenantPackage>(_fixture, tenant, TenantPackage.SingletonId);
            await DeleteAsync<TenantPackageFile>(_fixture, tenant, TenantPackageFile.SingletonId);
        });

        var (response, body) = await UpgradeAsync(ready.Client, ready.Next, ready.Token);

        window.Fired.Should().BeTrue("the control: the record was deleted in the window");
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("Plan again");
        (await RoleAsync(_callers, tenant, ready.Role)).Description.Should().Be("first");
        (await RowAsync(_callers, tenant)).Should().BeNull("the upgrade does not write back a record that was deleted");
        (await FileAsync(_callers, tenant)).Should().BeNull("nor the file kept with it");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
        (await AuditAsync(_callers, tenant, "config.refused")).Single().Metadata!["status"].ToString().Should().Be("409");
    }

    /// <summary>
    /// A host that runs one function of the test when a save is about to write the tenant's package
    /// record as an update, which is the point where the upgrade has loaded the record and has its
    /// changes pending. It runs once, then disarms, so the other writer's own save does not run it again.
    /// </summary>
    private sealed class SaveWindow : Marten.DocumentSessionListenerBase
    {
        private static readonly Lock Gate = new();
        private static SaveWindow? _shared;
        private string? _tenant;
        private Func<Task>? _action;

        public WebApplicationFactory<Program> Factory { get; private set; } = null!;

        public bool Fired { get; private set; }

        public static SaveWindow Host(IntegrationTestFixture fixture)
        {
            lock (Gate)
            {
                if (_shared is null)
                {
                    var listener = new SaveWindow();
                    listener.Factory = fixture.WithWebHostBuilder(builder =>
                        builder.ConfigureServices(services => Marten.MartenServiceCollectionExtensions.ConfigureMarten(services, options => options.Listeners.Add(listener))));
                    _shared = listener;
                }

                return _shared;
            }
        }

        public void Arm(string tenant, Func<Task> action)
        {
            Fired = false;
            _tenant = tenant;
            _action = action;
        }

        public override async Task BeforeSaveChangesAsync(Marten.IDocumentSession session, CancellationToken token)
        {
            var action = _action;
            if (action is null || session.TenantId != _tenant || !session.PendingChanges.Updates().OfType<TenantPackage>().Any())
            {
                return;
            }

            _action = null;
            Fired = true;
            await action();
        }
    }

    [Fact]
    public async Task Smoke_two_upgrades_of_one_tenant_at_once_apply_one_and_refuse_the_other()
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
