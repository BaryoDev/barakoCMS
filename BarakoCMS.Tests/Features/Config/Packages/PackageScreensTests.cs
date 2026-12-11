using System.Net;
using BarakoCMS.Tests.Features.Config.Screens;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>A solution package may carry screens, and a package is held to the same rules as any other document that does (#1202).</summary>
[Collection("Integration2")]
public class PackageScreensTests(IntegrationTestFixture fixture)
{
    private readonly ConfigCallers _callers = new(fixture);
    private readonly ScreenConfigKit _kit = new(fixture);

    private static (string Type, string Role, string Slug) Names() =>
        (TestNames.Compact("visit"), TestNames.Compact("Desk "), ScreenKit.Slug("pkg"));

    /// <summary>A package holding a type, a role that reads it, and a screen for the role. Extra sections go in <paramref name="more"/>.</summary>
    private static Dictionary<string, object> Package(string type, string role, string slug, params (string Section, object Body)[] more)
    {
        (string, object)[] sections =
        [
            ("contentTypes", new Dictionary<string, object> { [type] = TypeDoc("Visit", "Title", "Notes") }),
            ("roles", new Dictionary<string, object> { [role] = RoleDoc("desk") }),
            ("permissionRules", new Dictionary<string, object> { [$"{role}/{type}"] = RuleDoc(false) }),
            ("screens", new Dictionary<string, object> { [slug] = Body(type, ["Title", "Notes"], [role]) }),
            .. more.Where(m => m.Section != "screens"),
        ];
        return Manifest(TestNames.Compact("pk"), "1.0.0", null, sections);
    }

    [Fact]
    public async Task A_package_may_carry_screens_and_a_role_member_sees_the_screen()
    {
        var tenant = await _callers.TenantAsync();
        var admin = await _callers.SuperAdminAsync(tenant);
        var (type, role, slug) = Names();
        var package = Package(type, role, slug);

        var (planned, plan) = await PackagePlanAsync(admin, package);
        var (installed, body) = await PackageInstallAsync(admin, package, plan.GetProperty("package").GetProperty("hash").GetString());

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        ChangesIn(plan).Should().Contain($"screens/{slug} create");
        installed.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var stored = await _callers.InTenantAsync(null, s => s.Query<Role>().SingleAsync(r => r.Name == role && r.TenantSlug == tenant, Ct));
        var member = await _kit.Screens.ClientAsync(tenant, stored!);
        var page = await ScreenKit.BodyAsync(await member.GetAsync("/api/screens", Ct));
        ScreenKit.Slugs(page).Should().Equal(slug);
        (await _kit.StoredAsync(tenant)).Single().RoleIds.Should().Equal(stored!.Id.ToString());
    }

    [Fact]
    public async Task A_package_that_leaves_out_a_stored_screen_answers_409_and_one_without_the_section_does_not()
    {
        var tenant = await _callers.TenantAsync();
        var admin = await _callers.SuperAdminAsync(tenant);
        var (type, role, slug) = Names();
        var kept = ScreenKit.Slug("own");
        await _kit.StoreScreenAsync(tenant, kept, "elsewhere", ["Title"], [Guid.NewGuid()]);

        var withSection = Package(type, role, slug);
        var (planned, plan) = await PackagePlanAsync(admin, withSection);
        var (refused, body) = await PackageInstallAsync(admin, withSection, plan.GetProperty("package").GetProperty("hash").GetString());
        var storedAfterRefusal = await _kit.StoredAsync(tenant);

        var without = Package(type, role, slug);
        without.Remove("screens");
        var (_, controlPlan) = await PackagePlanAsync(admin, without);
        var (accepted, controlBody) = await PackageInstallAsync(admin, without, controlPlan.GetProperty("package").GetProperty("hash").GetString());

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        ChangesIn(plan).Should().Contain($"screens/{kept} destructive");
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        storedAfterRefusal.Select(s => s.Slug).Should().Equal([kept], "the refused install wrote nothing");
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, controlBody.ToString());
        (await _kit.StoredAsync(tenant)).Select(s => s.Slug).Should().Equal([kept], "a package that does not name the section leaves the screens alone");
    }

    [Fact]
    public async Task A_package_screen_may_name_a_platform_role()
    {
        var tenant = await _callers.TenantAsync();
        var admin = await _callers.SuperAdminAsync(tenant);
        var (type, _, slug) = Names();
        var platform = new Role
        {
            Id = Guid.NewGuid(), Name = TestNames.Compact("Shared Desk "), IsPlatform = true, Permissions = [ScreenKit.Reads(type)],
        };
        await _callers.StoreInTenantAsync(null, platform);
        var package = Manifest(TestNames.Compact("pk"), "1.0.0", null,
            ("contentTypes", new Dictionary<string, object> { [type] = TypeDoc("Visit", "Title", "Notes") }),
            ("screens", new Dictionary<string, object> { [slug] = Body(type, ["Title"], [platform.Name]) }));

        var (response, body) = await PlanThenInstallAsync(admin, package);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await _kit.StoredAsync(tenant)).Single().RoleIds.Should().Equal(platform.Id.ToString());
    }
}
