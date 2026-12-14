using System.Net.Http.Json;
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
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>The calls that plan an upgrade with its resolutions and install it, and readers for what an install records.</summary>
internal static class PackageUpgradeInstallCalls
{
    public static async Task<(HttpResponseMessage Response, JsonElement Body)> PlanResolvedAsync(
        HttpClient client, object document, object? resolutions)
    {
        var response = await client.PostAsJsonAsync("/api/config/packages/plan", new { document, resolutions }, Ct);
        return (response, await BodyAsync(response));
    }

    /// <summary>An install of <paramref name="document"/> that asks for an upgrade, with the hash of the file and what is given.</summary>
    public static async Task<(HttpResponseMessage Response, JsonElement Body)> UpgradeAsync(
        HttpClient client, object document, string? expectPlan, object? resolutions = null, bool allowDestructive = false, object? from = null)
    {
        var response = await client.PostAsJsonAsync("/api/config/packages/install", new
        {
            document,
            expectHash = HashOf(document),
            upgrade = new { expectPlan, allowDestructive, resolutions, from },
        }, Ct);
        return (response, await BodyAsync(response));
    }

    /// <summary>
    /// The way a command line upgrades: plan with the resolutions, take the token the plan returned, and install
    /// with the same resolutions.
    /// </summary>
    public static async Task<(HttpResponseMessage Response, JsonElement Body)> PlanThenUpgradeAsync(
        HttpClient client, object document, object? resolutions = null, bool allowDestructive = false)
    {
        var (planned, plan) = await PlanResolvedAsync(client, document, resolutions);
        planned.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, plan.ToString());
        return await UpgradeAsync(client, document, TokenOf(plan), resolutions, allowDestructive);
    }

    public static async Task<JsonElement> PlanTokenBodyAsync(HttpClient client, object document, object? resolutions = null)
    {
        var (response, body) = await PlanResolvedAsync(client, document, resolutions);
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, body.ToString());
        return body;
    }

    public static string[] ErrorsOf(JsonElement body) =>
        body.GetProperty("plan").GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).ToArray();

    public static Task<TenantPackage?> RowAsync(ConfigCallers callers, string tenant) =>
        callers.InTenantAsync(tenant, s => s.LoadAsync<TenantPackage>(TenantPackage.SingletonId, Ct));

    public static Task<TenantPackageFile?> FileAsync(ConfigCallers callers, string tenant) =>
        callers.InTenantAsync(tenant, s => s.LoadAsync<TenantPackageFile>(TenantPackageFile.SingletonId, Ct));

    public static async Task<List<AuditEvent>> AuditAsync(ConfigCallers callers, string tenant, string action) =>
        (await callers.InTenantAsync(null, s => s.Query<AuditEvent>().Where(e => e.TenantSlug == tenant && e.Action == action).ToListAsync(Ct)))!.ToList();

    public static async Task<Role> RoleAsync(ConfigCallers callers, string tenant, string name) =>
        (await callers.InTenantAsync(null, s => s.Query<Role>().SingleAsync(r => r.Name == name && r.TenantSlug == tenant, Ct)))!;

    public static Task<bool> HasWorkflowAsync(ConfigCallers callers, string tenant, string name) =>
        callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().AnyAsync(w => w.Name == name, Ct));

    /// <summary>A content type of the tenant for a workflow to watch. It is not part of any package.</summary>
    public static async Task<string> WatchedTypeAsync(ConfigCallers callers, string tenant)
    {
        var type = TestNames.Compact("watched");
        await callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        return type;
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        return string.IsNullOrWhiteSpace(text) || text[0] is not ('{' or '[')
            ? JsonDocument.Parse(JsonSerializer.Serialize(new { raw = text })).RootElement
            : JsonDocument.Parse(text).RootElement;
    }
}

/// <summary>
/// An installer built by hand for one tenant, so the runner that reads the tenant can be wrapped (to count
/// its runs, or to change the tenant just before one) and a capability can be taken from the caller.
/// </summary>
internal sealed class InstallHarness(IntegrationTestFixture fixture, ConfigCallers callers)
{
    public async Task<PackageRunResult> InstallAsync(
        string tenant, object document, UpgradeOptions options, Func<IContentBatchRunner, IContentBatchRunner>? wrap = null, string? denied = null)
    {
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<TenantContext>().Slug = tenant;
        var inner = services.GetRequiredService<IContentBatchRunner>();
        var runner = wrap?.Invoke(inner) ?? inner;
        ICallerCapabilities capabilities = new Withholding(services.GetRequiredService<ICallerCapabilities>(), denied);
        var providers = services.GetServices<IConfigProvider>().ToList();
        var session = services.GetRequiredService<IDocumentSession>();
        var engine = new ConfigEngine(
            providers, capabilities, runner, session, services.GetRequiredService<TenantContext>(),
            services.GetRequiredService<IPermissionResolver>(), services.GetRequiredService<barakoCMS.Infrastructure.OpenApi.DeliveryDocumentCache>());
        var installer = new PackageInstaller(
            engine, providers, session, services.GetRequiredService<TenantContext>(), services.GetRequiredService<ModuleCatalogue>(),
            new PackageUpgrade(engine, providers, runner, capabilities, session, services.GetRequiredService<barakoCMS.Features.Config.Test.RequiredTests>()), services.GetRequiredService<barakoCMS.Features.Config.Test.RequiredTests>());

        var userId = (await callers.InTenantAsync(null, s => s.Query<Membership>().SingleAsync(m => m.TenantSlug == tenant, Ct)))!.UserId;
        var caller = ConfigCaller.ForUser(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("UserId", userId.ToString()), new Claim("Username", $"cfg-{userId:n}"), new Claim("tenant", tenant)], "test")));
        services.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext =
            new Microsoft.AspNetCore.Http.DefaultHttpContext { User = caller.Principal!, RequestServices = services };

        var file = JsonSerializer.SerializeToElement(document, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return await installer.InstallAsync(file, HashOf(document), caller, Ct, options);
    }

    /// <summary>The real runner, counting each time work is handed to it.</summary>
    public sealed class CountingRunner(IContentBatchRunner inner) : IContentBatchRunner
    {
        public int Runs { get; private set; }

        public Task<T> RunAsync<T>(Func<IServiceProvider, CancellationToken, Task<ContentBatchOutcome<T>>> work, CancellationToken ct)
        {
            Runs++;
            return inner.RunAsync(work, ct);
        }
    }

    /// <summary>The real runner, with another write committed before each run of its work starts.</summary>
    public sealed class BeforeRunner(IContentBatchRunner inner, Func<Task> before) : IContentBatchRunner
    {
        public Task<T> RunAsync<T>(Func<IServiceProvider, CancellationToken, Task<ContentBatchOutcome<T>>> work, CancellationToken ct) =>
            inner.RunAsync(async (scope, token) =>
            {
                await before();
                return await work(scope, token);
            }, ct);
    }

    /// <summary>What the caller holds, less one capability.</summary>
    private sealed class Withholding(ICallerCapabilities inner, string? denied) : ICallerCapabilities
    {
        public Task<bool> HoldsAsync(ClaimsPrincipal caller, string capability, CancellationToken ct = default) =>
            string.Equals(capability, denied, StringComparison.OrdinalIgnoreCase) ? Task.FromResult(false) : inner.HoldsAsync(caller, capability, ct);
    }
}
