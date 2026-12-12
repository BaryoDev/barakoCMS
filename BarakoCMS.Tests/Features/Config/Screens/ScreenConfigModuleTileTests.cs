using System.Net;
using System.Text.Json.Nodes;
using BarakoCMS.Tests.Features.Screens;
using BarakoCMS.Tests.Features.Screens.Dashboards;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>A dashboard tile a module's source feeds, in the <c>screens</c> section of a config document (#1202, slice 2c).</summary>
[Collection("Integration1")]
public class ScreenConfigModuleTileTests(IntegrationTestFixture fixture)
{
    private readonly ScreenConfigKit _kit = new(fixture);
    private readonly ModuleTileKit _module = new(fixture);

    private static Dictionary<string, object?> Dashboard(World w, object[] tiles) => new()
    {
        ["title"] = "Shop",
        ["kind"] = "dashboard",
        ["roles"] = new[] { w.Clerk.Name },
        ["order"] = 0,
        ["parameters"] = new[] { DashboardKit.Day("start") },
        ["tiles"] = tiles,
    };

    private static object[] Tiles() =>
    [
        ModuleTileKit.Tile("paid", "number", "Shop.revenue", new Dictionary<string, string> { ["region"] = "north", ["mode"] = "normal" }, bindFrom: "start"),
        ModuleTileKit.Tile("by-label", "chart", "Shop.revenue", new Dictionary<string, string> { ["region"] = "north", ["groups"] = "3" }),
    ];

    [Fact]
    public async Task A_module_tile_exports_and_the_export_applied_back_plans_nothing()
    {
        var w = await _kit.WorldAsync();
        var admin = await _kit.Callers.SuperAdminAsync(w.Tenant, _module.Host);
        var slug = ScreenKit.Slug("dsh");
        var saved = await ScreenKit.SaveAsync(admin, ForRoute(slug, Dashboard(w, Tiles())));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));

        var (_, export) = await ExportAsync(admin, "screens");
        var screens = export.GetProperty("screens");
        var (_, same) = await PlanAsync(admin, new { version = 1, screens });
        var edited = JsonNode.Parse(screens.GetRawText())!;
        edited[slug]!["tiles"]![0]!["settings"]!["region"] = "south";
        var (_, settingsEdit) = await PlanAsync(admin, new { version = 1, screens = edited });
        edited = JsonNode.Parse(screens.GetRawText())!;
        edited[slug]!["tiles"]![0]!["settings"] = new JsonObject { ["mode"] = "normal", ["region"] = "north" };
        var (_, reordered) = await PlanAsync(admin, new { version = 1, screens = edited });

        var tile = screens.GetProperty(slug).GetProperty("tiles")[0];
        tile.GetProperty("source").GetString().Should().Be("Shop.revenue");
        tile.GetProperty("settings").GetProperty("region").GetString().Should().Be("north");
        tile.TryGetProperty("query", out _).Should().BeFalse("a module tile has no query to write");
        screens.GetProperty(slug).GetProperty("tiles").GetArrayLength().Should().Be(2);
        Errors(same).Should().BeEmpty();
        Changes(same).Should().BeEmpty("an export applied back is what is stored");
        Changes(settingsEdit).Should().Equal($"screens/{slug} change");
        Changes(reordered).Should().BeEmpty("the order the settings are written in is not a difference");
    }

    [Fact]
    public async Task A_document_applied_to_a_host_without_the_module_is_a_plan_error_naming_the_source_and_writes_nothing()
    {
        var w = await _kit.WorldAsync();
        var onModule = await _kit.Callers.SuperAdminAsync(w.Tenant, _module.Host);
        var slug = ScreenKit.Slug("dsh");
        (await ScreenKit.SaveAsync(onModule, ForRoute(slug, Dashboard(w, Tiles())))).StatusCode.Should().Be(HttpStatusCode.OK);
        var (_, export) = await ExportAsync(onModule, "screens");
        var screens = JsonNode.Parse(export.GetProperty("screens").GetRawText())!;
        screens[slug]!["title"] = "Changed on the target";
        var document = new { version = 1, screens };
        var before = (await _kit.StoredAsync(w.Tenant)).Single();

        var (_, plan) = await PlanAsync(w.Admin, document);
        var (applied, _) = await ApplyAsync(w.Admin, document);
        var (_, control) = await PlanAsync(onModule, document);

        Errors(plan).Should().Equal(
            $"'{slug}': tiles: Tile 'paid': the tile source 'Shop.revenue' is not installed on this server.",
            $"'{slug}': tiles: Tile 'by-label': the tile source 'Shop.revenue' is not installed on this server.");
        Changes(plan).Should().BeEmpty();
        applied.StatusCode.Should().NotBe(HttpStatusCode.OK);
        var after = (await _kit.StoredAsync(w.Tenant)).Single();
        after.Title.Should().Be(before.Title, "nothing was written");
        Errors(control).Should().BeEmpty("the control: a host that has the module takes the same document");
        Changes(control).Should().Equal($"screens/{slug} change");
    }

    [Fact]
    public async Task A_documents_module_tile_is_refused_with_the_routes_words_for_its_settings()
    {
        var w = await _kit.WorldAsync();
        var admin = await _kit.Callers.SuperAdminAsync(w.Tenant, _module.Host);
        var slug = ScreenKit.Slug("dsh");
        var bad = Dashboard(w, [ModuleTileKit.Tile("paid", "number", "Shop.revenue", new Dictionary<string, string> { ["colour"] = "red" })]);

        var route = await ScreenKit.SaveAsync(admin, ForRoute(slug, bad));
        var (_, plan) = await PlanAsync(admin, new { version = 1, screens = new Dictionary<string, object> { [slug] = bad } });

        route.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var reasons = (await ScreenKit.BodyAsync(route)).GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("reason").GetString()!).ToList();
        reasons.Should().HaveCount(2, "an unknown setting and a missing region");
        Errors(plan).Should().BeEquivalentTo(reasons.Select(r => $"'{slug}': tiles: {r}"), "the plan says what the route says, word for word");
    }
}
