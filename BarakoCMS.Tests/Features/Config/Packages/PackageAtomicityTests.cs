using System.Net;
using System.Security.Claims;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// A solution package is all or nothing: the configuration, the record of the package and the audit
/// entry commit together, and any failure before the commit leaves none of them (#1204).
/// </summary>
[Collection("Integration2")]
public class PackageAtomicityTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageAtomicityTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
    }

    private async Task<bool> HasTypeAsync(string tenant, string type) =>
        await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().AnyAsync(t => t.Name == type, Ct));

    private async Task<bool> HasRoleAsync(string tenant, string role) =>
        await _callers.InTenantAsync(null, s => s.Query<Role>().AnyAsync(r => r.Name == role && r.TenantSlug == tenant, Ct));

    private async Task<bool> HasFileAsync(string tenant) =>
        await _callers.InTenantAsync(tenant, s => s.Query<TenantPackageFile>().AnyAsync(Ct));

    private async Task<bool> HasAuditAsync(string tenant, string action) =>
        await _callers.InTenantAsync(null, s => s.Query<AuditEvent>().AnyAsync(e => e.TenantSlug == tenant && e.Action == action, Ct));

    [Fact]
    public async Task A_section_that_fails_its_plan_last_leaves_no_content_type_no_role_and_no_record()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var (document, type, role) = Sample();
        // siteSettings runs last (order 600) and refuses a key other than 'site'.
        document["siteSettings"] = new Dictionary<string, object> { ["other"] = new { status = "Published" } };

        var (response, body) = await PackageInstallAsync(client, document, HashOf(document));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.GetProperty("plan").GetProperty("sections").EnumerateArray()
            .Single(s => s.GetProperty("section").GetString() == "siteSettings").GetProperty("errors").EnumerateArray().Should().NotBeEmpty();
        (await HasTypeAsync(tenant, type)).Should().BeFalse("the content type is rolled back with the rest");
        (await HasRoleAsync(tenant, role)).Should().BeFalse("the role is rolled back with the rest");
        (await InstalledAsync(client)).Should().BeNull();
        (await HasFileAsync(tenant)).Should().BeFalse("the file is kept in the install's transaction, so a refused install keeps none");
        (await HasAuditAsync(tenant, "package.installed")).Should().BeFalse();
    }

    [Fact]
    public async Task A_section_that_fails_while_it_applies_rolls_back_the_sections_before_it()
    {
        var host = LateFailingHost();
        var failing = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(failing, host);
        var (document, type, role) = Sample();
        document[LateFailingProvider.Name] = new Dictionary<string, object> { ["x"] = new { } };

        var (response, body) = await PackageInstallAsync(client, document, HashOf(document));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.GetProperty("plan").GetProperty("sections").EnumerateArray()
            .Single(s => s.GetProperty("section").GetString() == LateFailingProvider.Name)
            .GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(LateFailingProvider.Failure);
        (await HasTypeAsync(failing, type)).Should().BeFalse("the content type was staged and applied before the late failure, and is rolled back");
        (await HasRoleAsync(failing, role)).Should().BeFalse();
        (await InstalledAsync(client)).Should().BeNull();
        (await HasFileAsync(failing)).Should().BeFalse();
        (await HasAuditAsync(failing, "package.installed")).Should().BeFalse();

        // The control: the same host installs a package that does not name the failing section.
        var fine = await _callers.TenantAsync();
        var fineClient = await _callers.SuperAdminAsync(fine, host);
        var (ok, okBody) = await PlanThenInstallAsync(fineClient, Sample().Document);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, okBody.ToString());
        (await InstalledAsync(fineClient)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_record_that_cannot_be_inserted_answers_409_and_rolls_the_configuration_back()
    {
        var tenant = await _callers.TenantAsync();
        await _callers.SuperAdminAsync(tenant);
        var (document, type, role) = Sample(name: "blog-starter");
        var theirs = new TenantPackage { Name = "other-package", Version = "9.9.9", Hash = new string('b', 64), InstalledAt = DateTime.UtcNow };

        using var scope = _fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<TenantContext>().Slug = tenant;
        // Another install commits its record after this one has read that the tenant has none, and before it inserts its own.
        var runner = new BeforeRunner(services.GetRequiredService<IContentBatchRunner>(), () => _callers.StoreInTenantAsync(tenant, theirs));
        var providers = services.GetServices<IConfigProvider>().ToList();
        var engine = new ConfigEngine(
            providers, services.GetRequiredService<ICallerCapabilities>(), runner, services.GetRequiredService<IDocumentSession>(),
            services.GetRequiredService<TenantContext>(), services.GetRequiredService<IPermissionResolver>(),
            services.GetRequiredService<barakoCMS.Infrastructure.OpenApi.DeliveryDocumentCache>());
        var upgrade = new PackageUpgrade(
            engine, providers, runner, services.GetRequiredService<ICallerCapabilities>(), services.GetRequiredService<IDocumentSession>(),
            services.GetRequiredService<barakoCMS.Features.Config.Test.RequiredTests>());
        var installer = new PackageInstaller(
            engine, providers, services.GetRequiredService<IDocumentSession>(), services.GetRequiredService<TenantContext>(),
            services.GetRequiredService<ModuleCatalogue>(), upgrade, services.GetRequiredService<barakoCMS.Features.Config.Test.RequiredTests>());
        var caller = await CallerAsync(tenant, services);

        // The file as the request binder reads it (web defaults), which is also how HashOf writes it.
        var file = JsonSerializer.SerializeToElement(document, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var result = await installer.InstallAsync(file, HashOf(document), caller, Ct);

        result.StatusCode.Should().Be(409, JsonSerializer.Serialize(result.Body));
        result.Body.Plan.Errors.Should().ContainSingle().Which.Should().Contain("Plan again")
            .And.NotContain("expectHash", "the install got past the hash and lost at the commit");
        (await HasTypeAsync(tenant, type)).Should().BeFalse("the content type was applied in the same transaction as the record that failed");
        (await HasRoleAsync(tenant, role)).Should().BeFalse();
        var stored = await _callers.InTenantAsync(tenant, s => s.LoadAsync<TenantPackage>(TenantPackage.SingletonId, Ct));
        stored!.Name.Should().Be("other-package", "the record that won the race is the one that stays");
        (await HasFileAsync(tenant)).Should().BeFalse("the file was written in the transaction the lost race rolled back");
        (await HasAuditAsync(tenant, "package.installed")).Should().BeFalse();
    }

    private async Task<ConfigCaller> CallerAsync(string tenant, IServiceProvider services)
    {
        var userId = (await _callers.InTenantAsync(null, s => s.Query<Membership>().SingleAsync(m => m.TenantSlug == tenant, Ct)))!.UserId;
        var caller = ConfigCaller.ForUser(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("UserId", userId.ToString()), new Claim("Username", $"cfg-{userId:n}"), new Claim("tenant", tenant)], "test")));
        // A section that writes an entry reads the request, so there is one.
        services.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext =
            new Microsoft.AspNetCore.Http.DefaultHttpContext { User = caller.Principal!, RequestServices = services };
        return caller;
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

    /// <summary>The real runner, with another write committed before its work starts.</summary>
    private sealed class BeforeRunner(IContentBatchRunner inner, Func<Task> before) : IContentBatchRunner
    {
        public Task<T> RunAsync<T>(Func<IServiceProvider, CancellationToken, Task<ContentBatchOutcome<T>>> work, CancellationToken ct) =>
            inner.RunAsync(async (scope, token) =>
            {
                await before();
                return await work(scope, token);
            }, ct);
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
            IReadOnlyDictionary<string, JsonElement> desired, ConfigCaller caller, CancellationToken cancellationToken) =>
            Task.FromResult(new ConfigSectionPlan
            {
                Section = Name,
                Changes = [.. desired.Keys.Select(k => new ConfigChange { Key = k, Kind = ConfigChangeKind.Create, Summary = $"create {k}", Desired = desired[k] })],
            });

        public Task<IReadOnlyList<string>> ApplyAsync(ConfigSectionPlan plan, ConfigCaller caller, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([Failure]);
    }
}
