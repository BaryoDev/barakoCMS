using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using barakoCMS.Models;

namespace BarakoCMS.Tests;

/// <summary>
/// Cluster monitoring left the core for the BarakoCMS.Kubernetes module. On the shared host, which
/// does not run it, the route is gone and the module's settings are refused by name.
/// </summary>
/// <remarks>
/// The other half, a host that does run the module, is <c>KubernetesStatusEndpointTests</c>.
/// </remarks>
[Collection("Integration1")]
public class KubernetesModuleRemovalTests
{
    private readonly IntegrationTestFixture _factory;
    private static int _ipCounter;

    public KubernetesModuleRemovalTests(IntegrationTestFixture factory) => _factory = factory;

    private static string NextIp() =>
        $"203.0.113.{Interlocked.Increment(ref _ipCounter) % 250 + 1}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    public async Task The_cluster_route_is_not_served_by_the_core_to_the_roles_that_used_to_reach_it(string role)
    {
        var client = await ClientAsync(role);

        var response = await client.GetAsync("/api/monitoring/k8s", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A test that touches the module's assembly loads it, and the shared host scans every loaded
    /// assembly for endpoints. A host built after that must still start, and still not serve the
    /// route, because the module is not one of its modules.
    /// </summary>
    [Fact]
    public async Task A_host_started_after_the_module_assembly_is_loaded_starts_and_does_not_serve_the_route()
    {
        _ = typeof(BarakoCMS.Kubernetes.KubernetesModule).Assembly;
        var host = _factory.WithWebHostBuilder(_ => { });
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.StoredUserTokenAsync("SuperAdmin"));
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());

        var response = await client.GetAsync("/api/monitoring/k8s", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_other_monitoring_routes_are_still_served_by_the_core()
    {
        var client = await ClientAsync("SuperAdmin");

        var health = await client.GetAsync("/api/monitoring/health", Ct);

        health.StatusCode.Should().Be(HttpStatusCode.OK, "the control: 404 above is the route, not the whole prefix");
    }

    [Fact]
    public async Task The_switch_is_refused_while_the_module_is_not_loaded_and_the_refusal_names_the_package()
    {
        var client = await ClientAsync("SuperAdmin");
        await RemoveAsync("Kubernetes__Enabled");

        var response = await client.PostAsJsonAsync("/api/settings", new { key = "Kubernetes__Enabled", value = "true" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.Should().Contain("BarakoCMS.Kubernetes").And.Contain("Kubernetes__Enabled");
        (await StoredAsync("Kubernetes__Enabled")).Should().BeNull("refused has to mean not written");
    }

    [Fact]
    public async Task Any_other_key_of_the_module_is_refused_the_same_way()
    {
        var client = await ClientAsync("SuperAdmin");
        var key = $"Kubernetes__{Guid.NewGuid():N}";

        var response = await client.PostAsJsonAsync("/api/settings", new { key, value = "anything" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredAsync(key)).Should().BeNull();
    }

    /// <summary>
    /// No route deletes a setting, and a row stored while the module was loaded would otherwise
    /// stay on for good once the package is dropped.
    /// </summary>
    [Theory]
    [InlineData("false")]
    [InlineData("")]
    public async Task A_stored_switch_can_still_be_turned_off_or_cleared(string value)
    {
        var key = $"Kubernetes__{Guid.NewGuid():N}";
        await StoreAsync(new SystemSetting { Id = Guid.NewGuid(), Key = key, Value = "true" });
        var client = await ClientAsync("SuperAdmin");

        var response = await client.PostAsJsonAsync("/api/settings", new { key, value }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await StoredAsync(key))!.Value.Should().Be(value);
    }

    /// <summary>
    /// Turning off is for a row that exists. With none, saving false would only leave a junk row
    /// behind a switch that cannot do anything.
    /// </summary>
    [Theory]
    [InlineData("false")]
    [InlineData("")]
    public async Task Turning_off_a_switch_that_was_never_stored_is_refused_and_writes_nothing(string value)
    {
        var client = await ClientAsync("SuperAdmin");
        var key = $"Kubernetes__{Guid.NewGuid():N}";

        var response = await client.PostAsJsonAsync("/api/settings", new { key, value }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredAsync(key)).Should().BeNull();
    }

    [Fact]
    public async Task A_key_written_with_a_colon_is_refused_the_same_way()
    {
        var client = await ClientAsync("SuperAdmin");
        var key = $"Kubernetes:{Guid.NewGuid():N}";

        var response = await client.PostAsJsonAsync("/api/settings", new { key, value = "true" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredAsync(key)).Should().BeNull();
    }

    [Fact]
    public async Task A_key_that_only_starts_with_the_module_name_is_saved()
    {
        var client = await ClientAsync("SuperAdmin");
        var key = $"Kubernetesish{Guid.NewGuid():N}";

        var response = await client.PostAsJsonAsync("/api/settings", new { key, value = "true" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await StoredAsync(key))!.Value.Should().Be("true");
    }

    private async Task<HttpClient> ClientAsync(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.StoredUserTokenAsync(role));
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    private async Task StoreAsync(SystemSetting setting)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(setting);
        await session.SaveChangesAsync(Ct);
    }

    private async Task RemoveAsync(string key)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentStore>().LightweightSession();
        session.DeleteWhere<SystemSetting>(s => s.Key == key);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<SystemSetting?> StoredAsync(string key)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentStore>().QuerySession();
        return await session.Query<SystemSetting>().Where(s => s.Key == key).FirstOrDefaultAsync(Ct);
    }
}
