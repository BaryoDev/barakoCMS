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
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// Where the installed file of an upgrade plan comes from (the record, the caller, or nowhere), which way
/// the versions go, what the caller may read, and the checks the new file gets first (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageUpgradeBaselineTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageUpgradeBaselineTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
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

    private Task ForgetTheFileAsync(string tenant) => DeleteAsync<TenantPackageFile>(_fixture, tenant, TenantPackageFile.SingletonId);

    private static Dictionary<string, object> Bare(Dictionary<string, object> document) =>
        document.Where(p => p.Key != "package").ToDictionary(p => p.Key, p => p.Value);

    private static string[] Errors(JsonElement body) =>
        body.GetProperty("plan").GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).ToArray();

    [Fact]
    public async Task A_record_that_keeps_no_file_answers_baseline_missing_the_plain_diff_and_no_items()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        await ForgetTheFileAsync(tenant);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });

        var (response, body) = await PackagePlanAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("package").GetProperty("state").GetString().Should().Be("other-version");
        var upgrade = UpgradeOf(body);
        upgrade.GetProperty("baseline").GetString().Should().Be("missing");
        upgrade.GetProperty("fromVersion").GetString().Should().Be("1.0.0");
        upgrade.GetProperty("toVersion").GetString().Should().Be("1.1.0");
        upgrade.GetProperty("direction").GetString().Should().Be("upgrade");
        upgrade.GetProperty("items").GetArrayLength().Should().Be(0);
        upgrade.GetProperty("kept").EnumerateObject().Should().BeEmpty();
        upgrade.TryGetProperty("token", out _).Should().BeFalse("with no installed file there is nothing for an install to bind");
        Changes(body.GetProperty("plan")).Should().Contain($"roles/{role} change", "the control: the plan is the diff of the file against what is stored");
        var (_, plain) = await ConfigCallers.PlanAsync(client, Bare(next));
        JsonElement.DeepEquals(body.GetProperty("plan"), plain).Should().BeTrue("it is the plan the config route gives the same sections");
    }

    [Fact]
    public async Task A_file_the_caller_supplies_stands_in_for_the_one_that_is_not_kept()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var installed = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, installed);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        var (_, recorded) = await PackagePlanAsync(client, next);
        ItemsOf(recorded).Should().NotBeEmpty();
        await ForgetTheFileAsync(tenant);

        var (response, supplied) = await PlanFromAsync(client, next, installed);

        response.StatusCode.Should().Be(HttpStatusCode.OK, supplied.ToString());
        UpgradeOf(supplied).GetProperty("baseline").GetString().Should().Be("supplied");
        UpgradeOf(supplied).GetProperty("items").ToString().Should().Be(UpgradeOf(recorded).GetProperty("items").ToString());
        TokenOf(supplied).Should().Be(TokenOf(recorded), "the token binds what was planned and not where the installed file came from");
    }

    [Fact]
    public async Task A_supplied_file_that_is_not_the_one_this_tenant_installed_is_refused_with_400()
    {
        var (first, firstClient) = await NewTenantAsync();
        var (second, secondClient) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var firstFile = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        var secondFile = Pack("1.0.0", roles: new() { [TestNames.Compact("Other ")] = RoleDoc("other") });
        await InstallAsync(firstClient, firstFile);
        await InstallAsync(secondClient, secondFile);
        await ForgetTheFileAsync(first);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        var edited = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        ((Dictionary<string, object>)edited["package"])["title"] = "Edited title";

        foreach (var wrong in new[] { secondFile, edited })
        {
            var (response, body) = await PlanFromAsync(firstClient, next, wrong);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
            Errors(body).Should().ContainSingle().Which.Should().Contain("from is not the file this tenant installed").And.Contain(HashOf(wrong)).And.Contain(HashOf(firstFile));
            body.TryGetProperty("upgrade", out _).Should().BeFalse();
        }

        var (right, plan) = await PlanFromAsync(firstClient, next, firstFile);
        right.StatusCode.Should().Be(HttpStatusCode.OK, "the control: the file this tenant installed is accepted, so the refusals were the hash: " + plan);
    }

    [Fact]
    public async Task A_supplied_file_is_refused_when_the_record_keeps_its_file()
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var installed = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, installed);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });

        var (response, body) = await PlanFromAsync(client, next, installed);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        Errors(body).Should().ContainSingle().Which.Should().Contain("leave from out");
        var (none, withNull) = await PlanFromAsync(client, next, null);
        none.StatusCode.Should().Be(HttpStatusCode.OK, "the control: from left out, or null, is the plan the record answers: " + withNull);
        UpgradeOf(withNull).GetProperty("baseline").GetString().Should().Be("recorded");
    }

    [Fact]
    public async Task A_supplied_file_is_refused_for_a_state_other_than_another_version()
    {
        var (_, client) = await NewTenantAsync();
        var (document, _, _) = Sample(name: "blog-starter");

        var (none, noneBody) = await PlanFromAsync(client, document, document);
        await InstallAsync(client, document);
        var (same, sameBody) = await PlanFromAsync(client, document, document);

        none.StatusCode.Should().Be(HttpStatusCode.BadRequest, noneBody.ToString());
        Errors(noneBody).Should().ContainSingle().Which.Should().Contain("not another version");
        same.StatusCode.Should().Be(HttpStatusCode.BadRequest, sameBody.ToString());
        (await PackagePlanAsync(client, document)).Response.StatusCode.Should().Be(HttpStatusCode.OK, "the control: the same plan without from");
    }

    [Fact]
    public async Task A_from_that_is_not_an_object_is_refused_with_400()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        await ForgetTheFileAsync(tenant);

        var (response, body) = await PlanFromAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }), "just text");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.ToString().Should().Contain("from must be a solution package");
    }

    [Fact]
    public async Task A_supplied_file_over_the_package_limit_is_refused_with_400_before_anything_is_read_from_it()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var installed = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, installed);
        await ForgetTheFileAsync(tenant);
        var padded = new Dictionary<string, object>(installed) { ["padding"] = new string('x', PackageInstaller.MaxBytes + 10) };

        var (response, body) = await PlanFromAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }), padded);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString().Length > 500 ? body.ToString()[..500] : body.ToString());
        Errors(body).Should().ContainSingle().Which.Should().Contain("from is at most 2 MiB");
    }

    [Fact]
    public async Task A_stored_file_that_does_not_hash_to_the_record_is_not_a_baseline()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var installed = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        await InstallAsync(client, installed);
        var another = Pack("1.0.0", roles: new() { [TestNames.Compact("Other ")] = RoleDoc("other") });
        // The digest column says it is the record's file. The text says otherwise.
        await _callers.StoreInTenantAsync(tenant, new TenantPackageFile { Json = CanonicalOf(another), Sha256 = HashOf(installed) });
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });

        var (response, body) = await PackagePlanAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        UpgradeOf(body).GetProperty("baseline").GetString().Should().Be("missing", "the text is not the file the record hashed");
        var (supplied, suppliedBody) = await PlanFromAsync(client, next, installed);
        supplied.StatusCode.Should().Be(HttpStatusCode.OK, suppliedBody.ToString());
        UpgradeOf(suppliedBody).GetProperty("baseline").GetString().Should().Be("supplied");
    }

    [Fact]
    public async Task A_section_the_installed_file_names_and_this_server_does_not_know_is_left_out_of_the_comparison_with_a_note()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        // As if a module that owned the section was switched off since the install.
        var installed = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        installed["ghosts"] = new Dictionary<string, object> { ["boo"] = new { } };
        await _callers.StoreInTenantAsync(tenant,
            new TenantPackage
            {
                Name = "upgrade-pack", Version = "1.0.0", Title = "Blog starter", Hash = HashOf(installed),
                CoreVersionAtInstall = "6.0.0", Sections = ["ghosts", "roles"], InstalledAt = DateTime.UtcNow, InstalledBy = "ghost",
            },
            new TenantPackageFile { Json = CanonicalOf(installed), Sha256 = HashOf(installed) });

        var (response, body) = await PackagePlanAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        UpgradeOf(body).GetProperty("baseline").GetString().Should().Be("recorded", "the section is left out and the rest of the file is read");
        ItemsOf(body).Should().NotBeEmpty();
        NotesOf(body).Should().Contain(n => n.Contains("'ghosts' section, which this server does not know any more"));
    }

    [Fact]
    public async Task Two_tenants_running_one_package_name_with_different_files_are_each_planned_from_their_own()
    {
        var (_, firstClient) = await NewTenantAsync();
        var (_, secondClient) = await NewTenantAsync();
        var alpha = TestNames.Compact("Alpha ");
        var beta = TestNames.Compact("Beta ");
        var gamma = TestNames.Compact("Gamma ");
        var firstFile = Pack("1.0.0", roles: new() { [alpha] = RoleDoc("a") });
        var secondFile = Pack("1.0.0", roles: new() { [beta] = RoleDoc("b") });
        await InstallAsync(firstClient, firstFile);
        await InstallAsync(secondClient, secondFile);
        var next = Pack("1.1.0", roles: new() { [gamma] = RoleDoc("c") });

        var (_, first) = await PackagePlanAsync(firstClient, next);
        var (_, second) = await PackagePlanAsync(secondClient, next);

        UpgradeOf(first).GetProperty("baseline").GetString().Should().Be("recorded");
        ItemsOf(first).Select(i => i.GetProperty("key").GetString()).Should().BeEquivalentTo([alpha, gamma]);
        ItemsOf(second).Select(i => i.GetProperty("key").GetString()).Should().BeEquivalentTo([beta, gamma]);
        UpgradeOf(first).GetProperty("fromHash").GetString().Should().Be(HashOf(firstFile));
        UpgradeOf(second).GetProperty("fromHash").GetString().Should().Be(HashOf(secondFile));
        Outcome(ItemFor(first, "roles", alpha)!.Value).Should().Be("orphaned");
        Outcome(ItemFor(second, "roles", beta)!.Value).Should().Be("orphaned");
    }

    [Theory]
    [InlineData("1.0.0", "1.1.0", "upgrade")]
    [InlineData("1.1.0", "1.0.0", "downgrade")]
    [InlineData("1.0.0-rc.1", "1.0.0", "upgrade")]
    [InlineData("1.0.0", "1.0.0-rc.1", "downgrade")]
    [InlineData("1.0.0-alpha.2", "1.0.0-alpha.10", "upgrade")]
    [InlineData("2.0.0-rc.1", "1.9.0", "downgrade")]
    public async Task The_direction_is_the_semver_order_of_the_two_versions_and_a_downgrade_is_still_shown_in_full(string installed, string next, string direction)
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack(installed, roles: new() { [role] = RoleDoc("first") }));

        var (response, body) = await PackagePlanAsync(client, Pack(next, roles: new() { [role] = RoleDoc("second") }));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        UpgradeOf(body).GetProperty("direction").GetString().Should().Be(direction);
        UpgradeOf(body).GetProperty("fromVersion").GetString().Should().Be(installed);
        UpgradeOf(body).GetProperty("toVersion").GetString().Should().Be(next);
        ItemsOf(body).Should().NotBeEmpty("a downgrade is shown with the same three way view, so a reviewer sees what it would change");
        Outcome(ItemFor(body, "roles", role)!.Value).Should().Be("changed");
    }

    [Fact]
    public async Task A_caller_who_may_not_read_a_section_either_file_names_is_refused_with_403_and_nothing_is_guessed()
    {
        var (tenant, admin) = await NewTenantAsync();
        var type = TestNames.Compact("watched");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        var role = TestNames.Compact("Desk ");
        var flow = TestNames.Compact("flow-");
        await InstallAsync(admin, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }, workflows: new() { [flow] = WorkflowDoc(type, "https://hooks.example.com/one") }));
        var both = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") }, workflows: new() { [flow] = WorkflowDoc(type, "https://hooks.example.com/two") });
        var workflowsOnly = Pack("1.1.0", workflows: new() { [flow] = WorkflowDoc(type, "https://hooks.example.com/two") });
        var noRoles = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig, SystemCapabilities.ManageWorkflows)]);
        var allRead = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig, SystemCapabilities.ManageWorkflows, SystemCapabilities.ManageRoles)]);

        var (control, controlBody) = await PackagePlanAsync(allRead, both);
        control.StatusCode.Should().Be(HttpStatusCode.OK, "the control: a caller who reads both sections gets the plan: " + controlBody);
        ItemsOf(controlBody).Should().NotBeEmpty();

        foreach (var file in new[] { both, workflowsOnly })
        {
            var (response, body) = await PackagePlanAsync(noRoles, file);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body.ToString());
            var refusals = body.GetProperty("plan").GetProperty("refusals").EnumerateArray().Select(r => r.GetString()!).ToList();
            refusals.Should().ContainSingle().Which.Should().Contain("'roles' section").And.Contain(SystemCapabilities.ManageRoles);
            body.TryGetProperty("upgrade", out _).Should().BeFalse();
        }
    }

    [Fact]
    public async Task A_caller_who_may_not_read_a_section_only_the_new_file_names_is_refused_with_403()
    {
        var (tenant, admin) = await NewTenantAsync();
        var type = TestNames.Compact("watched");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        var role = TestNames.Compact("Desk ");
        var flow = TestNames.Compact("flow-");
        await InstallAsync(admin, Pack("1.0.0", workflows: new() { [flow] = WorkflowDoc(type, "https://hooks.example.com/one") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("new") }, workflows: new() { [flow] = WorkflowDoc(type, "https://hooks.example.com/two") });
        var noRoles = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig, SystemCapabilities.ManageWorkflows)]);

        var (control, controlBody) = await PackagePlanAsync(admin, next);
        control.StatusCode.Should().Be(HttpStatusCode.OK, "the control: a caller who reads both sections gets the plan: " + controlBody);
        ItemsOf(controlBody).Should().NotBeEmpty();

        var (response, body) = await PackagePlanAsync(noRoles, next);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body.ToString());
        body.GetProperty("plan").GetProperty("refusals").EnumerateArray().Select(r => r.GetString()!).Should()
            .ContainSingle().Which.Should().Contain("'roles' section").And.Contain(SystemCapabilities.ManageRoles);
        body.TryGetProperty("upgrade", out _).Should().BeFalse();
        body.GetProperty("plan").GetProperty("sections").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_who_may_not_read_a_section_only_the_new_file_names_is_refused_before_anything_of_the_tenant_is_read()
    {
        var (tenant, admin) = await NewTenantAsync();
        var type = TestNames.Compact("watched");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        var flow = TestNames.Compact("flow-");
        await InstallAsync(admin, Pack("1.0.0", workflows: new() { [flow] = WorkflowDoc(type, "https://hooks.example.com/one") }));
        var next = Pack("1.1.0", roles: new() { [TestNames.Compact("Desk ")] = RoleDoc("new") }, workflows: new() { [flow] = WorkflowDoc(type, "https://hooks.example.com/two") });
        var file = JsonSerializer.SerializeToElement(next, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var (allowed, allowedReads) = await PlanThroughAsync(tenant, file, denied: null);
        var (refused, refusedReads) = await PlanThroughAsync(tenant, file, denied: SystemCapabilities.ManageRoles);

        allowed.StatusCode.Should().Be(200, JsonSerializer.Serialize(allowed.Body));
        allowedReads.Should().BeGreaterThan(0, "the control: a plan the caller may see reads the tenant through the runner");
        refused.StatusCode.Should().Be(403, JsonSerializer.Serialize(refused.Body));
        refused.Body.Upgrade.Should().BeNull();
        refused.Body.Plan.Refusals.Should().ContainSingle().Which.Should().Contain("'roles' section");
        refused.Body.Plan.Sections.Should().BeEmpty();
        refusedReads.Should().Be(0, "the caller may not read the roles, so no document of the tenant is read before the refusal");
    }

    /// <summary>
    /// A plan of <paramref name="file"/> by the tenant's admin, built by hand so the runner that reads the
    /// tenant can be counted, with <paramref name="denied"/> taken from what the caller holds.
    /// </summary>
    private async Task<(PackageRunResult Result, int Reads)> PlanThroughAsync(string tenant, JsonElement file, string? denied)
    {
        using var scope = _fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<TenantContext>().Slug = tenant;
        var runner = new CountingRunner(services.GetRequiredService<IContentBatchRunner>());
        ICallerCapabilities capabilities = new Withholding(services.GetRequiredService<ICallerCapabilities>(), denied);
        var providers = services.GetServices<IConfigProvider>().ToList();
        var session = services.GetRequiredService<IDocumentSession>();
        var engine = new ConfigEngine(
            providers, capabilities, runner, session, services.GetRequiredService<TenantContext>(),
            services.GetRequiredService<IPermissionResolver>(), services.GetRequiredService<barakoCMS.Infrastructure.OpenApi.DeliveryDocumentCache>());
        var installer = new PackageInstaller(
            engine, providers, session, services.GetRequiredService<TenantContext>(), services.GetRequiredService<ModuleCatalogue>(),
            new PackageUpgrade(engine, providers, runner, capabilities, session, services.GetRequiredService<barakoCMS.Features.Config.Test.RequiredTests>()), services.GetRequiredService<barakoCMS.Features.Config.Test.RequiredTests>());

        var userId = (await _callers.InTenantAsync(null, s => s.Query<Membership>().SingleAsync(m => m.TenantSlug == tenant, Ct)))!.UserId;
        var caller = ConfigCaller.ForUser(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("UserId", userId.ToString()), new Claim("Username", $"cfg-{userId:n}"), new Claim("tenant", tenant)], "test")));
        services.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext =
            new Microsoft.AspNetCore.Http.DefaultHttpContext { User = caller.Principal!, RequestServices = services };

        var result = await installer.PlanAsync(file, default, caller, Ct);
        return (result, runner.Runs);
    }

    /// <summary>The real runner, counting each time work is handed to it.</summary>
    private sealed class CountingRunner(IContentBatchRunner inner) : IContentBatchRunner
    {
        public int Runs { get; private set; }

        public Task<T> RunAsync<T>(Func<IServiceProvider, CancellationToken, Task<ContentBatchOutcome<T>>> work, CancellationToken ct)
        {
            Runs++;
            return inner.RunAsync(work, ct);
        }
    }

    /// <summary>What the caller holds, less one capability.</summary>
    private sealed class Withholding(ICallerCapabilities inner, string? denied) : ICallerCapabilities
    {
        public Task<bool> HoldsAsync(ClaimsPrincipal caller, string capability, CancellationToken ct = default) =>
            string.Equals(capability, denied, StringComparison.OrdinalIgnoreCase) ? Task.FromResult(false) : inner.HoldsAsync(caller, capability, ct);
    }

    [Fact]
    public async Task A_new_file_that_names_a_platform_role_is_refused_with_400_as_it_is_for_an_install()
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var shared = TestNames.Compact("Shared Desk ");
        await _callers.StoreInTenantAsync(null, new Role { Id = Guid.NewGuid(), Name = shared, Description = "before", IsPlatform = true });
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));

        var (response, body) = await PackagePlanAsync(client, Pack("1.1.0", roles: new() { [role] = RoleDoc("first"), [shared] = RoleDoc("after") }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        Errors(body).Should().ContainSingle().Which.Should().Contain($"'{shared}' is a platform role every tenant shares");
        body.TryGetProperty("upgrade", out _).Should().BeFalse();
        (await _callers.InTenantAsync(null, s => s.Query<Role>().SingleAsync(r => r.Name == shared, Ct)))!.Description.Should().Be("before");
    }

    [Fact]
    public async Task A_new_file_whose_requirement_is_not_met_is_refused_with_400_before_any_plan()
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await InstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var needy = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        ((Dictionary<string, object>)needy["package"])["requires"] = new { core = ">=999.0.0" };

        var (response, body) = await PackagePlanAsync(client, needy);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        Errors(body).Should().NotBeEmpty();
        body.TryGetProperty("upgrade", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_rule_the_tenant_holds_on_a_platform_role_is_kept_and_does_not_stop_the_plan()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string")));
        var role = TestNames.Compact("Desk");
        var shared = TestNames.Compact("Shared");
        object Rule(bool create) => new { read = new { enabled = true }, create = new { enabled = create } };
        Dictionary<string, object> Rules(string version, bool create) => Manifest("rules-pack", version, null,
            ("roles", new Dictionary<string, object> { [role] = RoleDoc("first") }),
            ("permissionRules", new Dictionary<string, object> { [$"{role}/{type}"] = Rule(create) }));
        await InstallAsync(client, Rules("1.0.0", create: false));
        // After the install, so the install's own plan did not see it. The tenant holds a rule on a role every tenant shares.
        await _callers.StoreInTenantAsync(null, new Role
        {
            Id = Guid.NewGuid(), Name = shared, IsPlatform = true,
            Permissions = [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true } }],
        });

        var (response, body) = await PackagePlanAsync(client, Rules("1.1.0", create: true));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        Changes(body.GetProperty("plan")).Should().Equal($"permissionRules/{role}/{type} change");
        body.GetProperty("plan").GetProperty("hasDestructiveChanges").GetBoolean().Should().BeFalse("the rule on the shared role is not the package's to remove");
        body.GetProperty("plan").GetProperty("refusals").GetArrayLength().Should().Be(0);
        body.GetProperty("plan").GetProperty("errors").GetArrayLength().Should().Be(0);
        KeptIn(body, "permissionRules").Should().Be(1);
        (await _callers.InTenantAsync(null, s => s.Query<Role>().SingleAsync(r => r.Name == shared, Ct)))!.Permissions
            .Should().ContainSingle().Which.ContentTypeSlug.Should().Be(type);
    }
}
