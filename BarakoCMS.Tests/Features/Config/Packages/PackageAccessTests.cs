using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// Who may use the solution package routes, what a tenant's record covers, and the roles a file may
/// not touch (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageAccessTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageAccessTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
    }

    [Fact]
    public async Task Every_package_route_needs_manage_config_and_the_rest_is_the_engines_own_gate()
    {
        var tenant = await _callers.TenantAsync();
        var (document, type, _) = Sample();
        var nothing = await _callers.ClientAsync(tenant, [await _callers.RoleAsync()]);
        var typesOnly = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageContentTypes)]);

        foreach (var client in new[] { nothing, typesOnly })
        {
            (await client.GetAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await PackagePlanAsync(client, document)).Response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await PackageInstallAsync(client, document, HashOf(document))).Response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.DeleteAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().AnyAsync(t => t.Name == type, Ct))).Should().BeFalse();
        (await InstalledAsync(await _callers.SuperAdminAsync(tenant))).Should().BeNull();
    }

    [Fact]
    public async Task A_caller_without_the_capability_for_a_section_is_refused_the_install_and_nothing_is_recorded()
    {
        var tenant = await _callers.TenantAsync();
        var (document, type, _) = Sample();
        var configOnly = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig)]);

        var (response, body) = await PackageInstallAsync(configOnly, document, HashOf(document));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body.ToString());
        (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().AnyAsync(t => t.Name == type, Ct))).Should().BeFalse();
        (await InstalledAsync(configOnly)).Should().BeNull("the 403 left no record");
    }

    [Fact]
    public async Task A_caller_with_manage_config_may_read_the_record_and_forget_it()
    {
        var tenant = await _callers.TenantAsync();
        var admin = await _callers.SuperAdminAsync(tenant);
        (await PlanThenInstallAsync(admin, Sample().Document)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var configOnly = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig)]);

        (await InstalledAsync(configOnly)).Should().NotBeNull();
        (await configOnly.DeleteAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await InstalledAsync(admin)).Should().BeNull();
    }

    [Fact]
    public async Task A_caller_with_no_sign_in_is_refused_every_package_route()
    {
        var tenant = await _callers.TenantAsync();
        var (document, _, _) = Sample();
        var signedIn = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig)]);
        (await InstalledAsync(signedIn)).Should().BeNull("the control: a signed-in caller reads the record");

        var anonymous = _fixture.CreateClient();
        anonymous.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"10.93.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}");

        (await anonymous.GetAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await PackagePlanAsync(anonymous, document)).Response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await PackageInstallAsync(anonymous, document, HashOf(document))).Response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.DeleteAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_record_is_the_tenants_own_and_another_tenant_neither_sees_nor_removes_it()
    {
        var one = await _callers.TenantAsync();
        var two = await _callers.TenantAsync();
        var first = await _callers.SuperAdminAsync(one);
        var second = await _callers.SuperAdminAsync(two);
        (await PlanThenInstallAsync(first, Sample(name: "blog-starter").Document)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        (await InstalledAsync(first)).Should().NotBeNull("the control: the first tenant has its record");
        (await InstalledAsync(second)).Should().BeNull();
        (await second.DeleteAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await InstalledAsync(first)).Should().NotBeNull("the second tenant's delete found nothing of its own and removed nothing");

        var (response, body) = await PlanThenInstallAsync(second, Sample(name: "shop-starter").Document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the second tenant runs a package of its own: " + body);
        (await InstalledAsync(second))!.Value.GetProperty("name").GetString().Should().Be("shop-starter");
        (await InstalledAsync(first))!.Value.GetProperty("name").GetString().Should().Be("blog-starter");
    }

    [Fact]
    public async Task A_role_of_the_tenant_is_installed_and_a_platform_role_of_the_same_name_is_refused()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var shared = TestNames.Compact("Shared Desk ");
        await _callers.StoreInTenantAsync(null, new Role { Id = Guid.NewGuid(), Name = shared, Description = "before", IsPlatform = true });
        var control = TestNames.Compact("Own ");
        (await PlanThenInstallAsync(client, Manifest("roles-only", "1.0.0", null, RolesSection(control)))).Response.StatusCode
            .Should().Be(HttpStatusCode.OK, "the control: a role the tenant owns installs");
        await client.DeleteAsync("/api/config/packages", Ct);
        var document = Manifest("shared-desk", "1.0.0", null, RolesSection(shared));

        var (planned, plan) = await PackagePlanAsync(client, document);
        var (installed, install) = await PackageInstallAsync(client, document, HashOf(document));

        planned.StatusCode.Should().Be(HttpStatusCode.BadRequest, plan.ToString());
        installed.StatusCode.Should().Be(HttpStatusCode.BadRequest, install.ToString());
        install.GetProperty("plan").GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().ContainSingle()
            .Which.Should().Contain($"'{shared}' is a platform role every tenant shares");
        var role = await _callers.InTenantAsync(null, s => s.Query<Role>().SingleAsync(r => r.Name == shared, Ct));
        role!.Description.Should().Be("before", "the platform role is untouched");
        (await InstalledAsync(client)).Should().BeNull();
    }

    [Fact]
    public async Task A_permission_rule_on_a_platform_role_is_refused_too()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var shared = TestNames.Compact("Shared Rules ");
        var type = TestNames.Compact("post");
        await _callers.StoreInTenantAsync(null, new Role { Id = Guid.NewGuid(), Name = shared, IsPlatform = true });
        var document = Manifest("rule-pack", "1.0.0", null,
            TypesSection(ConfigCallers.Type(type, ("Title", "string"))),
            ("permissionRules", new Dictionary<string, object> { [$"{shared}/{type}"] = new { canRead = true } }));

        var (response, body) = await PackageInstallAsync(client, document, HashOf(document));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.GetProperty("plan").GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should()
            .ContainSingle().Which.Should().Contain("platform role every tenant shares");
        (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().AnyAsync(t => t.Name == type, Ct))).Should().BeFalse();
    }

    [Fact]
    public async Task The_record_holds_what_the_tenant_may_read_and_no_secret()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var (document, _, _) = Sample();
        (await PlanThenInstallAsync(client, document)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.GetAsync("/api/config/packages", Ct);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;

        var names = body.GetProperty("installed").EnumerateObject().Select(p => p.Name).ToList();
        names.Should().BeEquivalentTo(["name", "version", "title", "hash", "sections", "installedAt", "installedBy", "hasBaseline", "previousVersion", "upgradedAt", "upgradedBy"]);
    }
}
