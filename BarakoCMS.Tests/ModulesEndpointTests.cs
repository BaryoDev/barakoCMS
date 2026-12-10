using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using BarakoCMS.FeatureFlags;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// GET /api/modules, from issue #185: which modules this instance saw, whether each runs (#170),
/// what the schema preflight found for each (#519), and nothing else.
/// </summary>
/// <remarks>
/// The fixture's own host configures module services directly, turns discovery off, and so gets an
/// empty <see cref="ModuleCatalogue"/> from <c>AddBarakoCMS</c>, which is what the endpoint reads.
/// So the listing tests build a host that replaces the catalogue with three entries, and the shared
/// host stands in for a deployment running no modules at all.
/// </remarks>
[Collection("Integration1")]
public class ModulesEndpointTests
{
    private readonly IntegrationTestFixture _factory;

    public ModulesEndpointTests(IntegrationTestFixture factory) => _factory = factory;

    // Recorded out of alphabetical order, with one module declaring a contract version and one
    // leaving it at the unstated default, because both are cases the contract accepts, and one
    // that the enabled list left off, which is the case the catalogue exists to report.
    private const string Zulu = "Zulu Probe Module";
    private const string Alpha = "Alpha Probe Module";
    private const string Mike = "Mike Probe Module";
    private const string ViewScreens = "view_probe_screens";
    private const string ManageScreens = "manage_probe_screens";
    private const string ViewCharts = "view_probe_charts";

    // One derived host for the whole class. Each WithWebHostBuilder call builds another server
    // against the shared database, and this needs exactly one.
    private static readonly Lock Gate = new();
    private static WebApplicationFactory<Program>? _withModules;

    private static readonly List<string> FlagWarnings = [];
    private static WebApplicationFactory<Program>? _withFlags;

    /// <summary>The real Feature Flags module in the catalogue, built the way the host builds it.</summary>
    private WebApplicationFactory<Program> HostWithFeatureFlags()
    {
        lock (Gate)
        {
            return _withFlags ??= _factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    var module = new FeatureFlagsModule();
                    services.AddSingleton(ModuleCatalogue.Of([module], [module], FlagWarnings.Add, FieldTypeRegistry.CanonicalName));
                }));
        }
    }

    private sealed class ChartModule : IBarakoModule
    {
        public string Name => "Charts Probe Module";
        public string? ConsoleRoutePrefix => "/api/charts-probe";
        public IReadOnlyList<ModuleScreen> ConsoleScreens { get; } =
        [
            new ModuleScreen(ModuleScreenKind.Chart, "sales", "Sales", ViewCharts)
            {
                Route = "/api/charts-probe/sales",
                ChartType = ModuleScreenChartType.Bar,
                XField = "month",
                Fields = [new ModuleScreenField("month", "string"), new ModuleScreenField("revenue", "money"), new ModuleScreenField("orders", "Integer")],
                Series = [new ModuleScreenSeries("revenue", " Revenue ", "PHP"), new ModuleScreenSeries("orders")],
                Order = 1,
            },
            new ModuleScreen(ModuleScreenKind.Table, "ledger", "Ledger", ViewCharts)
            {
                Route = "/api/charts-probe/ledger",
                Fields = [new ModuleScreenField("account", "string", "Account"), new ModuleScreenField("debit", "money")],
                TotalsFields = ["debit"],
                Order = 2,
            },
            new ModuleScreen(ModuleScreenKind.Chart, "broken", "Broken", ViewCharts)
            {
                Route = "/api/charts-probe/broken",
                ChartType = "area",
                XField = "month",
                Fields = [new ModuleScreenField("month", "string"), new ModuleScreenField("revenue", "money")],
                Series = [new ModuleScreenSeries("revenue")],
            },
        ];
    }

    private static readonly List<string> ChartWarnings = [];
    private static WebApplicationFactory<Program>? _withCharts;

    private WebApplicationFactory<Program> HostWithCharts()
    {
        lock (Gate)
        {
            return _withCharts ??= _factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    var module = new ChartModule();
                    services.AddSingleton(ModuleCatalogue.Of([module], [module], ChartWarnings.Add, FieldTypeRegistry.CanonicalName));
                }));
        }
    }

    private WebApplicationFactory<Program> HostWithModules()
    {
        lock (Gate)
        {
            return _withModules ??= _factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    // A plain AddSingleton after AddBarakoCMS registered the empty one: the last
                    // registration is the one the endpoint resolves.
                    services.AddSingleton(new ModuleCatalogue(
                    [
                        new ModuleCatalogueEntry(Zulu, ModuleContract.Version, Enabled: true)
                        {
                            PackageId = "Zulu.Probe",
                            PackageVersion = "1.2.3",
                            Category = ModuleCategory.Insight,
                            Description = "A probe",
                            Glyph = "flag",
                            ConsoleRoutePrefix = "/api/zulu",
                            Cards = [new ConsoleCard("recent", "Recent reports", "/api/reports/summary", "Refresh"), new ConsoleCard("plain", "Plain", "/api/reports/plain")],
                            Screens =
                            [
                                new ModuleScreen(ModuleScreenKind.List, "reports", "Reports", ViewScreens)
                                {
                                    ContentType = "probe-report",
                                    Fields = [new ModuleScreenField("Title", "string", "Report title"), new ModuleScreenField("Amount", "money")],
                                    Order = 2,
                                },
                                new ModuleScreen(ModuleScreenKind.Detail, "audit", "Audit", ManageScreens)
                                {
                                    ContentType = "probe-report",
                                    Fields = [new ModuleScreenField("Title", "string")],
                                    Order = 1,
                                },
                                new ModuleScreen(ModuleScreenKind.Form, "settle", "Settle", ManageScreens)
                                {
                                    Fields = [new ModuleScreenField("Note", "text")],
                                    Actions = [new ModuleScreenAction("settle", "Settle now", "POST", "/api/zulu/settle/{id}")],
                                    Order = 5,
                                },
                            ],
                        },
                        new ModuleCatalogueEntry(Mike, 0, Enabled: false)
                        {
                            ConsoleRoutePrefix = "/api/mike",
                            Cards = [new ConsoleCard("hidden", "Hidden", "/api/mike/summary")],
                            Screens = [new ModuleScreen(ModuleScreenKind.List, "hidden", "Hidden", ViewScreens) { ContentType = "probe-report", Fields = [new ModuleScreenField("Title", "string")] }],
                        },
                        new ModuleCatalogueEntry(Alpha, 0, Enabled: true),
                    ]));
                }));
        }
    }

    [Fact]
    public async Task It_lists_the_modules_the_host_registered()
    {
        var client = await AdminClientFor(HostWithModules());

        var response = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = await ItemsAsync(response);
        items.Should().HaveCount(3, "the host saw three modules, and an empty list would make every assertion below vacuous");
        // Ordered, and the host recorded them in another order: two calls, and two deployments
        // of the same set, have to agree on the order.
        items.Select(i => i.GetProperty("name").GetString()).Should().Equal([Alpha, Mike, Zulu]);
        items[0].GetProperty("contractVersion").GetInt32().Should().Be(0, "a module that states no contract version reports the unstated default");
        items[2].GetProperty("contractVersion").GetInt32().Should().Be(ModuleContract.Version);
    }

    [Fact]
    public async Task It_reports_the_identity_a_module_declared_and_null_for_one_that_declared_nothing()
    {
        var client = await AdminClientFor(HostWithModules());

        var response = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        var items = await ItemsAsync(response);
        items.Should().HaveCount(3);
        var zulu = items.Single(i => i.GetProperty("name").GetString() == Zulu);
        zulu.GetProperty("packageId").GetString().Should().Be("Zulu.Probe");
        zulu.GetProperty("packageVersion").GetString().Should().Be("1.2.3");
        zulu.GetProperty("category").GetString().Should().Be("Insight");
        zulu.GetProperty("description").GetString().Should().Be("A probe");
        zulu.GetProperty("glyph").GetString().Should().Be("flag");
        var alpha = items.Single(i => i.GetProperty("name").GetString() == Alpha);
        foreach (var field in new[] { "packageId", "packageVersion", "category", "description", "glyph" })
        {
            alpha.GetProperty(field).ValueKind.Should().Be(JsonValueKind.Null, field);
        }
    }

    /// <summary>
    /// Issue #170: a module the enabled list left off is still installed, and an operator asking
    /// "is it off, or not there" needs the two told apart. Off is listed with enabled false; not
    /// there is not listed.
    /// </summary>
    [Fact]
    public async Task A_module_the_enabled_list_left_off_is_listed_with_enabled_false()
    {
        var client = await AdminClientFor(HostWithModules());

        var response = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        var items = await ItemsAsync(response);
        items.Should().HaveCount(3);
        items.Select(i => (i.GetProperty("name").GetString(), i.GetProperty("enabled").GetBoolean()))
            .Should().Equal([(Alpha, true), (Mike, false), (Zulu, true)]);
    }

    /// <summary>
    /// "None" is an answer. A 404 here would be indistinguishable from a route that never shipped,
    /// which is the thing a client library asking this question is trying to tell apart.
    /// </summary>
    [Fact]
    public async Task A_host_with_no_registered_modules_answers_with_an_empty_list()
    {
        var client = await AdminClientFor(_factory);

        var response = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ItemsAsync(response)).Should().BeEmpty();
    }

    /// <summary>
    /// The whole security argument for this endpoint. A module knows its configuration section, its
    /// assemblies and therefore its file paths; none of that is a module fact, all of it is
    /// reconnaissance, and the response carries three fields so there is nowhere for it to hide.
    /// </summary>
    [Fact]
    public async Task It_reports_the_name_the_versions_enabled_schema_and_identity_fields_and_nothing_else()
    {
        var client = await AdminClientFor(HostWithModules());

        var response = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        var items = await ItemsAsync(response);
        items.Should().NotBeEmpty("with no items there are no property names to check");

        foreach (var item in items)
        {
            item.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                ["name", "contractVersion", "enabled", "schemaState", "schemaChanges",
                    "packageId", "packageVersion", "category", "description", "glyph", "cards", "screens", "consoleRoutePrefix"]);
        }
    }

    [Fact]
    public async Task It_returns_the_cards_of_an_enabled_module_and_none_for_a_disabled_one()
    {
        var client = await AdminClientFor(HostWithModules());

        var response = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        var items = await ItemsAsync(response);
        var zulu = items.Single(i => i.GetProperty("name").GetString() == Zulu);
        var cards = zulu.GetProperty("cards").EnumerateArray().ToArray();
        cards.Should().HaveCount(2);
        cards[0].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["id", "title", "route", "refreshLabel"]);
        cards[0].GetProperty("id").GetString().Should().Be("recent");
        cards[0].GetProperty("title").GetString().Should().Be("Recent reports");
        cards[0].GetProperty("route").GetString().Should().Be("/api/reports/summary");
        cards[0].GetProperty("refreshLabel").GetString().Should().Be("Refresh");
        cards[1].GetProperty("id").GetString().Should().Be("plain");
        cards[1].GetProperty("refreshLabel").ValueKind.Should().Be(JsonValueKind.Null);
        items.Single(i => i.GetProperty("name").GetString() == Mike)
            .GetProperty("cards").GetArrayLength().Should().Be(0, "a module that is not enabled lists no cards");
        items.Single(i => i.GetProperty("name").GetString() == Alpha)
            .GetProperty("cards").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_screen_gated_by_a_capability_the_caller_lacks_is_absent_and_present_for_a_caller_who_holds_it()
    {
        var viewer = await ClientWithCapabilitiesAsync(HostWithModules(), barakoCMS.Models.SystemCapabilities.ViewModules, ViewScreens);
        var manager = await ClientWithCapabilitiesAsync(HostWithModules(), barakoCMS.Models.SystemCapabilities.ViewModules, ViewScreens, ManageScreens);

        var viewerBody = await (await viewer.GetAsync("/api/modules", TestContext.Current.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var viewerScreens = ScreensOf(await ItemsAsync(await viewer.GetAsync("/api/modules", TestContext.Current.CancellationToken)), Zulu);
        var managerScreens = ScreensOf(await ItemsAsync(await manager.GetAsync("/api/modules", TestContext.Current.CancellationToken)), Zulu);

        viewerScreens.Select(s => s.GetProperty("slug").GetString()).Should().Equal(["reports"], "the viewer lacks the capability the audit and settle screens name");
        managerScreens.Select(s => s.GetProperty("slug").GetString()).Should().Equal(["audit", "reports", "settle"], "sorted by the declared order");

        // Nothing in the answer says a hidden screen exists: not its slug, not the capability it names.
        viewerBody.Should().NotContain(ManageScreens).And.NotContain("\"audit\"").And.NotContain("\"settle\"");
        viewerScreens.Concat(managerScreens).Select(s => s.EnumerateObject().Select(p => p.Name))
            .Should().OnlyContain(names => !names.Contains("capability"));
    }

    [Fact]
    public async Task The_order_is_renumbered_among_the_screens_the_caller_sees_so_a_gap_shows_nothing()
    {
        var viewer = await ClientWithCapabilitiesAsync(HostWithModules(), barakoCMS.Models.SystemCapabilities.ViewModules, ViewScreens);
        var admin = await AdminClientFor(HostWithModules());

        var viewerScreens = ScreensOf(await ItemsAsync(await viewer.GetAsync("/api/modules", TestContext.Current.CancellationToken)), Zulu);
        var adminScreens = ScreensOf(await ItemsAsync(await admin.GetAsync("/api/modules", TestContext.Current.CancellationToken)), Zulu);

        viewerScreens.Should().ContainSingle();
        viewerScreens[0].GetProperty("order").GetInt32().Should().Be(0, "it was declared 2, and the screens before it are not the viewer's to know about");
        adminScreens.Select(s => s.GetProperty("order").GetInt32()).Should().Equal(0, 1, 2);
    }

    [Fact]
    public async Task A_caller_who_can_list_modules_but_holds_no_screen_capability_gets_an_empty_screens_list()
    {
        var client = await ClientWithCapabilitiesAsync(HostWithModules(), barakoCMS.Models.SystemCapabilities.ViewModules);

        var items = await ItemsAsync(await client.GetAsync("/api/modules", TestContext.Current.CancellationToken));

        items.Should().HaveCount(3);
        items.Should().OnlyContain(i => i.GetProperty("screens").GetArrayLength() == 0);
    }

    [Fact]
    public async Task It_reports_the_parameters_of_each_screen_the_caller_may_see()
    {
        var client = await AdminClientFor(HostWithModules());

        var items = await ItemsAsync(await client.GetAsync("/api/modules", TestContext.Current.CancellationToken));

        var screens = ScreensOf(items, Zulu).Where(s => s.GetProperty("slug").GetString() != "audit").ToArray();
        screens.Should().HaveCount(2);
        screens[0].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            ["kind", "slug", "title", "contentType", "route", "fields", "actions", "order", "chartType", "xField", "series", "totalsFields", "links", "parameters", "stats"]);
        screens[0].GetProperty("chartType").ValueKind.Should().Be(JsonValueKind.Null);
        screens[0].GetProperty("xField").ValueKind.Should().Be(JsonValueKind.Null);
        screens[0].GetProperty("series").GetArrayLength().Should().Be(0);
        screens[0].GetProperty("totalsFields").GetArrayLength().Should().Be(0);
        screens[0].GetProperty("kind").GetString().Should().Be("list");
        screens[0].GetProperty("contentType").GetString().Should().Be("probe-report");
        screens[0].GetProperty("route").ValueKind.Should().Be(JsonValueKind.Null);
        var fields = screens[0].GetProperty("fields").EnumerateArray().ToArray();
        fields.Should().HaveCount(2);
        fields[0].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["name", "type", "label", "options"]);
        fields[0].GetProperty("label").GetString().Should().Be("Report title");
        fields[1].GetProperty("label").ValueKind.Should().Be(JsonValueKind.Null);
        var action = screens[1].GetProperty("actions").EnumerateArray().Single();
        action.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["name", "label", "method", "path"]);
        action.GetProperty("method").GetString().Should().Be("POST");
        action.GetProperty("path").GetString().Should().Be("/api/zulu/settle/{id}");
    }

    [Fact]
    public async Task It_reports_the_chart_and_table_parameters_and_leaves_out_the_chart_that_broke_a_rule()
    {
        var client = await ClientWithCapabilitiesAsync(HostWithCharts(), barakoCMS.Models.SystemCapabilities.ViewModules, ViewCharts);

        var screens = ScreensOf(await ItemsAsync(await client.GetAsync("/api/modules", TestContext.Current.CancellationToken)), "Charts Probe Module");

        screens.Select(s => s.GetProperty("slug").GetString()).Should().Equal("sales", "ledger");
        ChartWarnings.Should().ContainSingle().Which.Should().Contain("'broken'").And.Contain("chart type");
        var chart = screens[0];
        chart.GetProperty("kind").GetString().Should().Be("chart");
        chart.GetProperty("route").GetString().Should().Be("/api/charts-probe/sales");
        chart.GetProperty("chartType").GetString().Should().Be("bar");
        chart.GetProperty("xField").GetString().Should().Be("month");
        chart.GetProperty("totalsFields").GetArrayLength().Should().Be(0);
        var series = chart.GetProperty("series").EnumerateArray().ToArray();
        series.Should().HaveCount(2);
        series[0].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["field", "label", "unit"]);
        series[0].GetProperty("field").GetString().Should().Be("revenue");
        series[0].GetProperty("label").GetString().Should().Be("Revenue");
        series[0].GetProperty("unit").GetString().Should().Be("PHP");
        series[1].GetProperty("label").ValueKind.Should().Be(JsonValueKind.Null);
        series[1].GetProperty("unit").ValueKind.Should().Be(JsonValueKind.Null);
        chart.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("type").GetString()).Should().Equal("string", "money", "int");

        var table = screens[1];
        table.GetProperty("kind").GetString().Should().Be("table");
        table.GetProperty("route").GetString().Should().Be("/api/charts-probe/ledger");
        table.GetProperty("totalsFields").EnumerateArray().Select(f => f.GetString()).Should().Equal("debit");
        table.GetProperty("chartType").ValueKind.Should().Be(JsonValueKind.Null);
        table.GetProperty("series").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_chart_or_table_gated_by_a_capability_the_caller_lacks_is_absent()
    {
        var client = await ClientWithCapabilitiesAsync(HostWithCharts(), barakoCMS.Models.SystemCapabilities.ViewModules);

        var body = await (await client.GetAsync("/api/modules", TestContext.Current.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.Should().Contain("Charts Probe Module", "the module itself is listed").And.NotContain("\"sales\"").And.NotContain("\"ledger\"").And.NotContain(ViewCharts);
    }

    [Fact]
    public async Task A_module_without_screens_answers_an_empty_list_and_a_disabled_module_returns_none()
    {
        var client = await AdminClientFor(HostWithModules());

        var items = await ItemsAsync(await client.GetAsync("/api/modules", TestContext.Current.CancellationToken));

        items.Single(i => i.GetProperty("name").GetString() == Alpha)
            .GetProperty("screens").ValueKind.Should().Be(JsonValueKind.Array);
        ScreensOf(items, Alpha).Should().BeEmpty();
        ScreensOf(items, Mike).Should().BeEmpty("a module that is not enabled lists no screens, even to a caller holding the capability");
    }

    /// <summary>
    /// Issue #519. The shared host runs the store under CreateOrUpdate, where the preflight is off
    /// by default, so nothing was computed and the endpoint says so rather than guessing "ready".
    /// </summary>
    [Fact]
    public async Task A_host_whose_preflight_did_not_run_reports_the_schema_state_as_unknown()
    {
        var client = await AdminClientFor(HostWithModules());

        var response = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        var items = await ItemsAsync(response);
        items.Should().HaveCount(3);
        foreach (var item in items)
        {
            item.GetProperty("schemaState").GetString().Should().Be(ModuleSchemaState.Unknown);
            item.GetProperty("schemaChanges").EnumerateArray().Should().BeEmpty();
        }
    }

    [Fact]
    public async Task It_refuses_an_anonymous_caller()
    {
        var response = await HostWithModules().CreateClient()
            .GetAsync("/api/modules", TestContext.Current.CancellationToken);

        // Exactly 401. "Not 200" would be satisfied by a 404, which is what a route that was never
        // registered looks like, and the listing test above is the paired case that must still pass.
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task It_refuses_a_signed_in_caller_who_is_not_an_admin()
    {
        var client = await ClientFor(HostWithModules(), "User");

        var response = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Feature Flags declares one capability for every route it has, so there is no read-only caller
    /// to hide the edit screen from: a caller holds it and sees both screens, or does not and sees none.
    /// </summary>
    [Fact]
    public async Task Feature_flags_screens_show_for_a_caller_who_manages_flags_with_no_warning()
    {
        var client = await ClientWithCapabilitiesAsync(HostWithFeatureFlags(),
            barakoCMS.Models.SystemCapabilities.ViewModules, FeatureFlagCapabilities.ManageFeatureFlags);

        var screens = ScreensOf(await ItemsAsync(await client.GetAsync("/api/modules", TestContext.Current.CancellationToken)), "FeatureFlags");

        FlagWarnings.Should().BeEmpty();
        screens.Select(s => s.GetProperty("slug").GetString()).Should().Equal("flags", "flag");
        screens.Select(s => s.GetProperty("kind").GetString()).Should().Equal("list", "form");
        screens[0].GetProperty("route").GetString().Should().Be("/api/feature-flags/admin");
    }

    [Fact]
    public async Task Feature_flags_reports_its_route_prefix_to_a_caller_who_sees_its_screens()
    {
        var client = await ClientWithCapabilitiesAsync(HostWithFeatureFlags(),
            barakoCMS.Models.SystemCapabilities.ViewModules, FeatureFlagCapabilities.ManageFeatureFlags);

        var items = await ItemsAsync(await client.GetAsync("/api/modules", TestContext.Current.CancellationToken));

        var flags = items.Single(i => i.GetProperty("name").GetString() == "FeatureFlags");
        flags.GetProperty("consoleRoutePrefix").GetString().Should().Be("/api/feature-flags");
        ScreensOf(items, "FeatureFlags").Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_module_reports_no_route_prefix_when_it_declares_none_is_off_or_shows_the_caller_no_screen()
    {
        var admin = await AdminClientFor(HostWithModules());
        var adminItems = await ItemsAsync(await admin.GetAsync("/api/modules", TestContext.Current.CancellationToken));
        var noScreens = await ClientWithCapabilitiesAsync(HostWithModules(), barakoCMS.Models.SystemCapabilities.ViewModules);
        var noScreenItems = await ItemsAsync(await noScreens.GetAsync("/api/modules", TestContext.Current.CancellationToken));

        PrefixOf(adminItems, Zulu).Should().Be("/api/zulu");
        PrefixOf(adminItems, Alpha).Should().BeNull("it declares no prefix");
        PrefixOf(adminItems, Mike).Should().BeNull("a module that is not enabled lists nothing of its console");
        PrefixOf(noScreenItems, Zulu).Should().BeNull("the caller holds no capability any of its screens name");
    }

    private static string? PrefixOf(IReadOnlyList<JsonElement> items, string module)
        => items.Single(i => i.GetProperty("name").GetString() == module).GetProperty("consoleRoutePrefix").GetString();

    [Fact]
    public async Task Feature_flags_screens_are_hidden_from_a_caller_who_can_list_modules_but_not_manage_flags()
    {
        var client = await ClientWithCapabilitiesAsync(HostWithFeatureFlags(), barakoCMS.Models.SystemCapabilities.ViewModules);

        var items = await ItemsAsync(await client.GetAsync("/api/modules", TestContext.Current.CancellationToken));

        ScreensOf(items, "FeatureFlags").Should().BeEmpty();
    }

    [Fact]
    public void Every_route_and_action_a_feature_flags_screen_names_is_a_route_the_host_serves_under_the_screens_capability()
    {
        var served = HostWithFeatureFlags().Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(m => (Method: m, Path: "/" + e.RoutePattern.RawText!.TrimStart('/').ToLowerInvariant(), Endpoint: e)))
            .ToArray();

        var named = new FeatureFlagsModule().ConsoleScreens
            .SelectMany(s => s.Actions.Select(a => (a.Method, a.Path, s.Capability))
                .Concat(s.Route is null ? [] : [("GET", s.Route, s.Capability)]))
            .ToArray();

        named.Should().HaveCount(4);
        foreach (var (method, path, capability) in named)
        {
            var matches = served.Where(r => r.Method == method && r.Path == path.ToLowerInvariant()).ToArray();
            matches.Should().ContainSingle($"a screen names {method} {path}");
            matches[0].Endpoint.Metadata.GetMetadata<barakoCMS.Infrastructure.Auth.RequiredCapability>()
                .Should().NotBeNull($"{method} {path} is gated on a capability")
                .And.Subject.As<barakoCMS.Infrastructure.Auth.RequiredCapability>().Capability
                .Should().Be(capability, $"the screen that names {method} {path} must show for exactly the callers its route answers");
        }
    }

    [Fact]
    public async Task Feature_flags_screens_are_hidden_from_an_admin_who_holds_the_capability_only_through_a_tenant_membership()
    {
        // The routes refuse such a caller (PlatformScope.HoldsGloballyAsync), so showing the screens would lead to a 403.
        var slug = $"flagscreens-{Guid.NewGuid():N}"[..24];
        var roleId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(new barakoCMS.Models.Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
            session.Store(new barakoCMS.Models.Role
            {
                Id = roleId, Name = $"Flag Tenant Admin {Guid.NewGuid():N}",
                SystemCapabilities = [barakoCMS.Models.SystemCapabilities.ViewModules, FeatureFlagCapabilities.ManageFeatureFlags],
            });
            session.Store(new barakoCMS.Models.User { Id = userId, Username = $"tenant-{userId:n}", Email = $"tenant-{userId:n}@example.com" });
            session.Store(new barakoCMS.Models.Membership
            {
                Id = Guid.NewGuid(), UserId = userId, TenantSlug = slug,
                Status = barakoCMS.Models.MembershipStatus.Active, RoleIds = [roleId],
            });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var client = HostWithFeatureFlags().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(
            roles: ["Admin"], userId: userId.ToString(),
            additionalClaims: new Dictionary<string, string> { ["tenant"] = slug, ["Username"] = $"tenant-{userId:n}" }));
        client.DefaultRequestHeaders.Add("X-Tenant", slug);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, "198.51.100.77");

        var response = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        ScreensOf(await ItemsAsync(response), "FeatureFlags").Should().BeEmpty();
    }

    /// <summary>
    /// A renderer reads a field by name from the route's JSON, so the names must be the ones the
    /// routes send and accept. A POST built from the form's field names has to come back with the
    /// same values (a name the route did not know would be dropped, not refused), and every list
    /// field has to be a property of a returned item.
    /// </summary>
    [Fact]
    public async Task Feature_flags_screen_fields_are_the_json_names_the_routes_send_and_accept()
    {
        var (token, _) = await TestHelpers.CreateAdminUserAsync(_factory);
        var client = HostWithFeatureFlags().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var screens = new FeatureFlagsModule().ConsoleScreens;
        var form = screens.Single(s => s.Kind == ModuleScreenKind.Form);
        var list = screens.Single(s => s.Kind == ModuleScreenKind.List);
        var key = $"screen-{Guid.NewGuid():N}"[..24];
        var sample = new Dictionary<string, object>
        {
            ["key"] = key, ["description"] = "from a screen", ["enabled"] = true, ["rolloutPercent"] = 40,
            ["tenantSlugs"] = new[] { "probe-tenant" }, ["userEmails"] = new[] { "probe@example.com" }, ["visibility"] = "Admin",
        };
        form.Fields.Select(f => f.Name).Should().BeEquivalentTo(sample.Keys);

        try
        {
            var save = await client.PostAsJsonAsync(form.Actions.Single().Path, form.Fields.ToDictionary(f => f.Name, f => sample[f.Name]), TestContext.Current.CancellationToken);
            save.EnsureSuccessStatusCode();
            var saved = await save.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
            foreach (var field in form.Fields)
            {
                saved.GetProperty(field.Name).GetRawText().Should().Be(
                    JsonSerializer.Serialize(sample[field.Name]), $"the save route accepted '{field.Name}'");
            }

            var rows = await client.GetFromJsonAsync<JsonElement>(list.Route!, TestContext.Current.CancellationToken);
            var row = rows.EnumerateArray().Single(r => r.GetProperty("key").GetString() == key);
            foreach (var field in list.Fields)
            {
                row.TryGetProperty(field.Name, out _).Should().BeTrue($"the list route sends '{field.Name}'");
            }
        }
        finally
        {
            await client.DeleteAsync($"/api/feature-flags/admin/{key}", TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// The edit link carries a row into the form. Opening it and saving must change nothing, which is
    /// red if the list leaves out a field the form has (the save would then clear it).
    /// </summary>
    [Fact]
    public async Task Saving_the_form_filled_from_a_row_changes_nothing()
    {
        var (token, _) = await TestHelpers.CreateAdminUserAsync(_factory);
        var client = HostWithFeatureFlags().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var screens = new FeatureFlagsModule().ConsoleScreens;
        var form = screens.Single(s => s.Kind == ModuleScreenKind.Form);
        var list = screens.Single(s => s.Kind == ModuleScreenKind.List);
        var link = list.Links.Single(l => l.Name == "edit");
        var key = $"screen-{Guid.NewGuid():N}"[..24];
        var ct = TestContext.Current.CancellationToken;

        try
        {
            (await client.PostAsJsonAsync(form.Actions.Single().Path, new Dictionary<string, object>
            {
                ["key"] = key, ["description"] = "kept", ["enabled"] = true, ["rolloutPercent"] = 40,
                ["tenantSlugs"] = new[] { "probe-tenant", "other-tenant" }, ["userEmails"] = new[] { "probe@example.com" }, ["visibility"] = "Admin",
            }, ct)).EnsureSuccessStatusCode();

            async Task<JsonElement> RowAsync() =>
                (await client.GetFromJsonAsync<JsonElement>(list.Route!, ct)).EnumerateArray().Single(r => r.GetProperty("key").GetString() == key);

            var before = await RowAsync();
            var body = link.Values.ToDictionary(v => v.Target, v => before.GetProperty(v.Field));
            body.Should().HaveCount(7, "the link carries every field of the form");
            (await client.PostAsJsonAsync(form.Actions.Single().Path, body, ct)).EnsureSuccessStatusCode();
            var after = await RowAsync();

            foreach (var property in before.EnumerateObject().Where(p => p.Name != "updatedAt"))
            {
                after.GetProperty(property.Name).GetRawText().Should().Be(property.Value.GetRawText(), $"'{property.Name}' is carried by the link");
            }

            before.GetProperty("tenantSlugs").GetArrayLength().Should().Be(2, "the list sends the targeting the link reads");
        }
        finally
        {
            await client.DeleteAsync($"/api/feature-flags/admin/{key}", ct);
        }
    }

    /// <summary>
    /// The options of the visibility field are what the save route accepts and what the list route
    /// sends back, so a console that offers them can neither send a value the route refuses nor show
    /// a raw value it has no label for.
    /// </summary>
    [Fact]
    public async Task The_visibility_options_are_exactly_the_values_the_save_route_accepts()
    {
        var (token, _) = await TestHelpers.CreateAdminUserAsync(_factory);
        var client = HostWithFeatureFlags().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var screens = new FeatureFlagsModule().ConsoleScreens;
        var form = screens.Single(s => s.Kind == ModuleScreenKind.Form);
        var list = screens.Single(s => s.Kind == ModuleScreenKind.List);
        var ct = TestContext.Current.CancellationToken;

        foreach (var screen in new[] { form, list })
        {
            screen.Fields.Single(f => f.Name == "visibility").Options.Select(o => o.Value)
                .Should().BeEquivalentTo(Enum.GetNames<FlagVisibility>());
        }

        foreach (var option in form.Fields.Single(f => f.Name == "visibility").Options)
        {
            var key = $"screen-{Guid.NewGuid():N}"[..24];
            try
            {
                var save = await client.PostAsJsonAsync(form.Actions.Single().Path, new { key, enabled = true, visibility = option.Value }, ct);
                save.EnsureSuccessStatusCode();
                var rows = await client.GetFromJsonAsync<JsonElement>(list.Route!, ct);
                rows.EnumerateArray().Single(r => r.GetProperty("key").GetString() == key)
                    .GetProperty("visibility").GetString().Should().Be(option.Value, "the list sends the value the option names");
            }
            finally
            {
                await client.DeleteAsync($"/api/feature-flags/admin/{key}", ct);
            }
        }
    }

    private static async Task<IReadOnlyList<JsonElement>> ItemsAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);

        // Cloned, because the items outlive the JsonDocument this using disposes.
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.Clone())
            .ToArray();
    }

    private static IReadOnlyList<JsonElement> ScreensOf(IReadOnlyList<JsonElement> items, string module)
        => items.Single(i => i.GetProperty("name").GetString() == module).GetProperty("screens").EnumerateArray().ToArray();

    /// <summary>A caller whose only role carries exactly these capabilities, and no role name the gate honours.</summary>
    private Task<HttpClient> ClientWithCapabilitiesAsync(WebApplicationFactory<Program> host, params string[] capabilities)
        => new ModuleCallers(_factory).WithCapabilitiesAsync(host, capabilities);

    private Task<HttpClient> AdminClientFor(WebApplicationFactory<Program> host)
        => ClientFor(host, "SuperAdmin", "Admin");

    private Task<HttpClient> ClientFor(WebApplicationFactory<Program> host, params string[] roleNames)
        => new ModuleCallers(_factory).WithRolesAsync(host, roleNames);
}
