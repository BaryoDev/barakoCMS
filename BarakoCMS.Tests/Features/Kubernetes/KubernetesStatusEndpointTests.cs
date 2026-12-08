using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using BarakoCMS.Kubernetes;
using BarakoCMS.Testing;
using FluentAssertions;
using Marten;
using Xunit;

namespace BarakoCMS.Tests.Features.Kubernetes;

/// <summary>
/// <c>GET /api/monitoring/k8s</c> from a host that runs the Kubernetes module, with the gate it had
/// when it was part of core, and the settings route that stores the module's switch.
/// </summary>
/// <remarks>
/// Its other half is <see cref="KubernetesModuleRemovalTests"/>: the same route answers 404 from the
/// shared core host, which does not run the module. A host of its own, in the Integration1
/// collection and on the fixture's JWT key, for the reasons <see cref="BarakoTestHostTests"/> gives.
/// </remarks>
[Collection("IntegrationSerial")]
public class KubernetesStatusEndpointTests : IClassFixture<KubernetesStatusEndpointTests.Host>
{
    private const string Route = "/api/monitoring/k8s";

    public sealed class Host : BarakoTestHost
    {
        public Host() : base(o =>
        {
            o.Modules.Add(new KubernetesModule());
            o.Settings["JWT:Key"] = IntegrationTestFixture.JwtKey;
        })
        {
        }
    }

    private readonly Host _host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public KubernetesStatusEndpointTests(Host host) => _host = host;

    [Fact]
    public async Task The_seeded_admin_is_answered_with_the_cluster_status_document()
    {
        var client = await _host.CreateAdminClientAsync(Ct);

        var response = await client.GetAsync(Route, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var status = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        status.GetProperty("isConnected").GetBoolean().Should().BeFalse("no cluster is switched on in this host");
        status.GetProperty("connectionMethod").GetString().Should().Be("None");
        status.GetProperty("nodes").GetArrayLength().Should().Be(0);
        status.GetProperty("deployments").GetArrayLength().Should().Be(0);
        status.GetProperty("error").GetString().Should().Contain("disabled via settings",
            "the switch is off until Kubernetes__Enabled is set, which is what a host without a cluster wants");
    }

    [Fact]
    public async Task An_anonymous_caller_is_refused()
    {
        var response = await _host.CreateClient().GetAsync(Route, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_plain_user_is_refused()
    {
        var client = await _host.CreateClientAsync("User", Ct);

        var response = await client.GetAsync(Route, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_seeded_Admin_role_alone_is_let_in()
    {
        // Not the seeded admin, which also holds SuperAdmin, whose wildcard satisfies any gate.
        var client = await _host.CreateClientAsync("Admin", Ct);

        var response = await client.GetAsync(Route, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_role_holding_only_view_monitoring_is_let_in_and_a_settings_route_is_not()
    {
        var role = $"Watcher-{Guid.NewGuid():N}"[..16];
        await using (var session = _host.OpenSession())
        {
            session.Store(new Role
            {
                Id = Guid.NewGuid(),
                Name = role,
                SystemCapabilities = [SystemCapabilities.ViewMonitoring],
            });
            await session.SaveChangesAsync(Ct);
        }
        var client = await _host.CreateClientAsync(role, Ct);

        var cluster = await client.GetAsync(Route, Ct);
        var settings = await client.GetAsync("/api/settings", Ct);

        cluster.StatusCode.Should().Be(HttpStatusCode.OK, "the route asks for view_monitoring and nothing more");
        settings.StatusCode.Should().Be(HttpStatusCode.Forbidden, "watching the cluster is not reading the settings");
    }

    [Fact]
    public async Task A_monitor_read_key_is_refused_the_route()
    {
        Guid ownerId;
        await using (var session = _host.OpenSession())
        {
            var admin = await session.Query<User>().FirstAsync(u => u.Username == _host.AdminUsername, Ct);
            ownerId = admin.Id;
        }
        var secret = "bcms_" + Guid.NewGuid().ToString("N");
        await using (var session = _host.OpenSession())
        {
            session.Store(new ApiKey
            {
                Id = Guid.NewGuid(),
                Name = "monitor",
                KeyHash = ApiKeyService.Hash(secret),
                Prefix = secret[..12],
                UserId = ownerId,
                TenantSlug = Tenant.DefaultSlug,
                Scopes = ["monitor:read"],
            });
            await session.SaveChangesAsync(Ct);
        }
        var request = new HttpRequestMessage(HttpMethod.Get, Route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);

        var response = await _host.CreateClient().SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a monitor:read key reaches the health and overview routes only, even for an owner who could read this one");
    }

    [Fact]
    public async Task The_module_is_listed_with_its_package_and_describes_its_route_as_version_1()
    {
        var client = await _host.CreateAdminClientAsync(Ct);

        var modules = await client.GetFromJsonAsync<JsonElement>("/api/modules", Ct);
        var describe = await client.GetFromJsonAsync<JsonElement>("/api/meta/describe", Ct);

        var entry = modules.GetProperty("items").EnumerateArray()
            .Single(m => m.GetProperty("name").GetString() == "Kubernetes");
        entry.GetProperty("enabled").GetBoolean().Should().BeTrue();
        entry.GetProperty("packageId").GetString().Should().Be("BarakoCMS.Kubernetes");
        describe.GetProperty("modules").EnumerateArray()
            .Single(m => m.GetProperty("name").GetString() == "Kubernetes")
            .GetProperty("httpContractVersion").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task The_switch_is_saved_through_the_settings_route_and_the_monitor_reads_it()
    {
        var client = await _host.CreateAdminClientAsync(Ct);

        try
        {
            var saved = await client.PostAsJsonAsync("/api/settings", new { key = "Kubernetes__Enabled", value = "true" }, Ct);

            saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
            await using (var session = _host.OpenSession())
            {
                var stored = await session.Query<SystemSetting>().SingleAsync(s => s.Key == "Kubernetes__Enabled", Ct);
                stored.Value.Should().Be("true");
                stored.Category.Should().Be(SettingCategory.Monitoring);
                stored.Description.Should().Be("Enable Kubernetes cluster monitoring");
            }

            var status = await client.GetFromJsonAsync<JsonElement>(Route, Ct);

            status.GetProperty("error").GetString().Should().NotContain("disabled via settings",
                "the stored switch is on, so the monitor went on to look for a cluster. "
              + "Whether one answers depends on the machine running this test, and is not what this asserts");
        }
        finally
        {
            // The host is shared by every test in the class, and the first one expects the switch off.
            await client.PostAsJsonAsync("/api/settings", new { key = "Kubernetes__Enabled", value = "false" }, Ct);
        }
    }
}
