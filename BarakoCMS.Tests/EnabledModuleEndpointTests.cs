using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using barakoCMS.Data;
using barakoCMS.Extensions;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A host that discovers every module this process references and enables one, booted the way
/// <c>BarakoCMS.Suite</c> boots, with FastEndpoints' own discovery left on.
/// </summary>
/// <remarks>
/// <c>BarakoTestHost</c> turns FastEndpoints' auto discovery off and names the endpoint assemblies
/// itself, so it cannot show what a real host maps. This host does not.
/// <para>
/// In the IntegrationSerial collection, and on the fixture's JWT key, for the reasons
/// <see cref="BarakoTestHostTests"/> gives: FastEndpoints keeps endpoint configuration and the
/// signing key in statics each host overwrites.
/// </para>
/// </remarks>
[Collection("IntegrationSerial")]
public sealed class EnabledModuleEndpointTests(EnabledModuleEndpointTests.Host host, IntegrationTestFixture fixture)
    : IClassFixture<EnabledModuleEndpointTests.Host>
{
    public sealed class Host : IAsyncLifetime
    {
        private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
            .WithImage("postgres:16-alpine")
            .WithDatabase("barako_enabled_modules")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();

        private WebApplication? _app;

        static Host() => AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

        public WebApplication App => _app ?? throw new InvalidOperationException("The host has not started.");

        public async ValueTask InitializeAsync()
        {
            await _postgres.StartAsync();

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = _postgres.GetConnectionString(),
                ["DATABASE_URL"] = string.Empty,
                ["JWT:Key"] = IntegrationTestFixture.JwtKey,
                ["JWT:Issuer"] = "BarakoTest",
                ["JWT:Audience"] = "BarakoClient",
                ["InitialAdmin:Username"] = "admin",
                ["InitialAdmin:Password"] = $"Test-{Guid.NewGuid():N}!",
                ["Seed:DemoContent"] = "false",
                // DiscoveryDefault turns discovery off for this process through the environment.
                ["BarakoCMS:Modules:Discover"] = "true",
                ["BarakoCMS:Modules:Enabled"] = "FeatureFlags",
            });

            builder.Services.AddBarakoCMS(builder.Configuration);

            var app = builder.Build();
            app.UseBarakoCMS();
            await app.ApplyMartenSchemaAsync();
            await DataSeeder.SeedAsync(app);
            await app.RunBarakoModuleSeedersAsync();
            await app.StartAsync();
            _app = app;
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null)
                await _app.DisposeAsync();
            await _postgres.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_enabled_module_answers()
    {
        var userId = await SeedUserAsync(barakoCMS.Models.SystemRoles.SuperAdminRoleId);

        var response = await Client(fixture.CreateToken(["SuperAdmin"], userId.ToString()))
            .GetAsync("/api/feature-flags/admin", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_module_left_off_the_enabled_list_has_no_config_section()
    {
        var userId = await SeedUserAsync(barakoCMS.Models.SystemRoles.SuperAdminRoleId);

        var response = await Client(fixture.CreateToken(["SuperAdmin"], userId.ToString()))
            .GetAsync("/api/config/export?sections=contents", TestContext.Current.CancellationToken);

        // An unknown section is refused, so naming it is a 400 and not an empty answer.
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().Contain("'contents' is not a section this server knows");

        var plain = await Client(fixture.CreateToken(["SuperAdmin"], userId.ToString()))
            .GetAsync("/api/config/export", TestContext.Current.CancellationToken);
        plain.StatusCode.Should().Be(HttpStatusCode.OK, await plain.Content.ReadAsStringAsync());
        var document = System.Text.Json.JsonDocument.Parse(await plain.Content.ReadAsStringAsync());
        document.RootElement.TryGetProperty("contents", out _).Should().BeFalse(
            "the module's section is only there when the module is enabled");
    }

    /// <summary>
    /// The describe document says what this deployment runs: the enabled module and what it
    /// brings, and nothing from a module the enabled list left off.
    /// </summary>
    [Fact]
    public async Task The_describe_document_lists_what_the_enabled_modules_bring_and_nothing_from_one_left_off()
    {
        var seen = host.App.Services.GetRequiredService<barakoCMS.Modules.ModuleCatalogue>().Entries;
        seen.Should().Contain(e => e.Name == "Portability" && !e.Enabled,
            "the control: Portability is installed here and switched off, so its absence below is the filter");

        var userId = await SeedUserAsync(barakoCMS.Models.SystemRoles.SuperAdminRoleId);
        var response = await Client(fixture.CreateToken(["SuperAdmin"], userId.ToString()))
            .GetAsync("/api/meta/describe", TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = System.Text.Json.JsonDocument.Parse(body);

        var modules = document.RootElement.GetProperty("modules").EnumerateArray()
            .Select(m => m.GetProperty("name").GetString())
            .ToList();
        modules.Should().Equal(["FeatureFlags"]);

        var capabilities = document.RootElement.GetProperty("capabilities").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("source").GetString());
        capabilities.Should().NotBeEmpty();
        capabilities.Should().ContainKey(BarakoCMS.FeatureFlags.FeatureFlagCapabilities.ManageFeatureFlags);
        capabilities[BarakoCMS.FeatureFlags.FeatureFlagCapabilities.ManageFeatureFlags].Should().Be("FeatureFlags",
            "a capability an enabled module's endpoint asks for is listed under that module");
        capabilities.Should().NotContainKey(BarakoCMS.Portability.PortabilityCapabilities.ExportContent,
            "a module left off serves no endpoint, so its capability is not one this deployment has");
    }

    /// <summary>
    /// Discovery loads a library that reaches only the contract and has no module attribute, to look
    /// inside it, and then leaves it out. FastEndpoints' auto discovery scans every loaded assembly,
    /// so the host has to leave it out of the endpoint scan too: its route would otherwise be mapped
    /// with the service its module never registered.
    /// </summary>
    [Fact]
    public async Task A_library_discovery_left_out_for_lacking_the_attribute_maps_none_of_its_endpoints()
    {
        AppDomain.CurrentDomain.GetAssemblies().Should().Contain(
            a => a.GetName().Name == "ContractOnlyUnmarkedProbe",
            "the control: the library is loaded, so only the host's filter keeps its endpoint out");
        host.App.Services.GetService<ContractOnlyProbe.UnmarkedProbeService>().Should().BeNull(
            "the control: its module was not registered, so the endpoint has nothing to resolve");

        var response = await host.App.GetTestClient()
            .GetAsync(ContractOnlyProbe.UnmarkedPingEndpoint.Route, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private HttpClient Client(string token)
    {
        var client = host.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<Guid> SeedUserAsync(params Guid[] roleIds)
    {
        using var scope = host.App.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Store(new barakoCMS.Models.User
        {
            Id = id,
            Username = $"enabled-{id:n}",
            Email = $"enabled-{id:n}@example.com",
            PasswordHash = "not-used",
            RoleIds = roleIds.ToList(),
        });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }
}
