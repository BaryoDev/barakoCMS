using System.Net;
using BarakoCMS.Tests.Features.Config.Packages;
using BarakoCMS.Tests.Features.Config.Screens;
using BarakoCMS.Tests.Features.Screens;
using BarakoCMS.Tests.Features.Screens.Dashboards;
using barakoCMS.Features.Screens;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Queries.QueryConfigKit;

namespace BarakoCMS.Tests.Features.Config.Queries;

/// <summary>
/// A dashboard names saved queries, and the <c>queries</c> section lets a document, a bundle and a package carry them (#1202). A tile
/// that names a query the document holds resolves, and one that neither the document nor the tenant holds is an error that names both.
/// </summary>
[Collection("Integration2")]
public class QueryConfigScreenTests(IntegrationTestFixture fixture)
{
    private readonly QueryConfigKit _kit = new(fixture);

    private static Dictionary<string, object?> Dashboard(string role, string query) => new()
    {
        ["title"] = "Visits",
        ["kind"] = "dashboard",
        ["roles"] = new[] { role },
        ["order"] = 0,
        ["parameters"] = Array.Empty<object>(),
        ["tiles"] = new[] { DashboardKit.Number("visits", query, "n") },
    };

    private static Dictionary<string, object> WithScreens(Dictionary<string, object> document, string slug, Dictionary<string, object?> screen)
    {
        document["screens"] = new Dictionary<string, object> { [slug] = screen };
        return document;
    }

    private static string[] ScreenErrors(System.Text.Json.JsonElement plan) => ScreenConfigKit.Lines(plan, "errors", "screens");

    private static string[] QueryErrors(System.Text.Json.JsonElement plan) => ScreenConfigKit.Lines(plan, "errors", "queries");

    [Fact]
    public async Task A_dashboard_in_the_same_document_resolves_a_tile_to_a_query_the_document_creates_and_the_apply_stores_both()
    {
        var w = await _kit.WorldAsync();
        var (query, screen) = (Slug("cnt"), ScreenKit.Slug("dash"));
        var document = WithScreens(Document((query, Count(w.Type.Name))), screen, Dashboard(w.Clerk.Name, query));

        var (_, plan) = await PlanAsync(w.Admin, document);
        var storedByPlan = await _kit.StoredAsync(w.Tenant);
        var (applied, body) = await ApplyAsync(w.Admin, document);

        ScreenErrors(plan).Should().BeEmpty();
        QueryErrors(plan).Should().BeEmpty();
        Changes(plan).Should().Equal($"queries/{query} create", $"screens/{screen} create");
        storedByPlan.Should().BeEmpty("a plan writes nothing, though the screens section is planned over the query it staged");
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await _kit.StoredAsync(w.Tenant)).Select(q => q.Slug).Should().Equal(query);
        (await _kit.Config.StoredAsync(w.Tenant)).Should().ContainSingle().Which.Tiles!.Select(t => t.Query).Should().Equal(query);
    }

    [Fact]
    public async Task A_dashboard_with_no_queries_section_and_a_missing_query_is_refused_in_the_save_routes_words()
    {
        var w = await _kit.WorldAsync();
        var (query, screen) = (Slug("cnt"), ScreenKit.Slug("dash"));

        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [screen] = Dashboard(w.Clerk.Name, query) } });

        ScreenErrors(plan).Should().Equal($"'{screen}': tiles: Tile 'visits': no saved query '{query}' exists in this tenant.");
    }

    [Fact]
    public async Task A_tile_naming_a_query_neither_the_document_nor_the_tenant_has_is_a_section_error_that_names_the_screen_and_the_query()
    {
        var w = await _kit.WorldAsync();
        var (other, screen) = (Slug("cnt"), ScreenKit.Slug("dash"));
        var document = WithScreens(Document((other, Count(w.Type.Name))), screen, Dashboard(w.Clerk.Name, "ghost-query"));

        var (planned, plan) = await PlanAsync(w.Admin, document);
        var (applied, _) = await ApplyAsync(w.Admin, document);

        planned.StatusCode.Should().Be(HttpStatusCode.OK);
        QueryErrors(plan).Should().BeEmpty("the queries section is fine, and it is the screens section that is wrong");
        ScreenErrors(plan).Should().Equal($"'{screen}': tiles: Tile 'visits': neither the queries section of this document nor this tenant has a saved query 'ghost-query'.");
        applied.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty("the document is applied whole or not at all");
    }

    [Fact]
    public async Task A_tile_naming_a_query_the_document_leaves_out_is_refused_though_the_tenant_held_it()
    {
        var w = await _kit.WorldAsync();
        var (held, other, screen) = (Slug("held"), Slug("cnt"), ScreenKit.Slug("dash"));
        await SaveOkAsync(w.Admin, held, Count(w.Type.Name));
        var leavesOut = WithScreens(Document((other, Count(w.Type.Name))), screen, Dashboard(w.Clerk.Name, held));
        var noSection = new Dictionary<string, object> { ["version"] = 1 };
        WithScreens(noSection, screen, Dashboard(w.Clerk.Name, held));

        var (_, plan) = await PlanAsync(w.Admin, leavesOut);
        var (_, control) = await PlanAsync(w.Admin, noSection);

        Changes(plan).Should().Contain($"queries/{held} destructive");
        ScreenErrors(plan).Should().Equal($"'{screen}': tiles: Tile 'visits': neither the queries section of this document nor this tenant has a saved query '{held}'.");
        ScreenErrors(control).Should().BeEmpty("the control: a document that does not manage queries leaves the query where the tile finds it");
    }

    [Fact]
    public async Task A_tile_naming_a_query_of_a_section_that_has_errors_says_the_section_was_not_applied()
    {
        var w = await _kit.WorldAsync();
        var (broken, screen) = (Slug("bad"), ScreenKit.Slug("dash"));
        var document = WithScreens(Document((broken, Count("ghost-type"))), screen, Dashboard(w.Clerk.Name, broken));

        var (_, plan) = await PlanAsync(w.Admin, document);

        QueryErrors(plan).Should().ContainSingle().Which.Should().StartWith($"'{broken}': ");
        ScreenErrors(plan).Should().Equal($"'{screen}': tiles: Tile 'visits': the saved query '{broken}' is in the queries section of this document, which is not applied while this document has errors, so this tile cannot be checked against it.");
    }

    [Fact]
    public async Task A_package_carries_a_dashboard_with_its_queries_and_an_upgrade_keys_a_query_as_queries_slash_slug()
    {
        var tenant = await _kit.Config.Callers.TenantAsync();
        var admin = await _kit.Config.Callers.SuperAdminAsync(tenant);
        var (type, role, screen) = (TestNames.Compact("visit"), TestNames.Compact("Desk "), ScreenKit.Slug("pkg"));
        var (first, second) = (Slug("one"), Slug("two"));
        Dictionary<string, object> File(string version, string query) => Manifest("dash-pack", version, null,
            ("contentTypes", new Dictionary<string, object> { [type] = TypeDoc("Visit", "Title", "Notes") }),
            ("roles", new Dictionary<string, object> { [role] = RoleDoc("desk") }),
            ("permissionRules", new Dictionary<string, object> { [$"{role}/{type}"] = RuleDoc(false) }),
            ("queries", new Dictionary<string, object> { [query] = Count(type) }),
            ("screens", new Dictionary<string, object> { [screen] = Dashboard(role, query) }));
        var v1 = File("1.0.0", first);

        var (_, plan) = await PackagePlanAsync(admin, v1);
        var (installed, body) = await PackageInstallAsync(admin, v1, plan.GetProperty("package").GetProperty("hash").GetString());
        var upgrade = await PlanUpgradeAsync(admin, File("1.1.0", second));

        ChangesIn(plan).Should().Contain([$"queries/{first} create", $"screens/{screen} create"]);
        installed.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await _kit.StoredAsync(tenant)).Select(q => q.Slug).Should().Equal(first);
        (await _kit.Config.StoredAsync(tenant)).Should().ContainSingle().Which.Kind.Should().Be(ScreenKinds.Dashboard);
        PackageUpgradeCalls.Outcome(ItemFor(upgrade, "queries", first)!.Value).Should().Be("removed", "the new file no longer has the query, and the section converges");
        PackageUpgradeCalls.Outcome(ItemFor(upgrade, "queries", second)!.Value).Should().Be("created");
        PackageUpgradeCalls.Outcome(ItemFor(upgrade, "screens", screen)!.Value).Should().Be("changed");
    }
}
