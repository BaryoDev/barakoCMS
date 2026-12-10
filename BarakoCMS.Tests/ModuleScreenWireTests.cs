using System.Net;
using System.Text.Json;
using barakoCMS.Core.Validation;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// What the two screen routes send for the members of slice 2: options, parameters and links. The
/// modules are built through the real catalogue, so the rules run, and a derived host serves them.
/// </summary>
[Collection("Integration1")]
public class ModuleScreenWireTests
{
    private const string Screens = "/api/modules/screens";
    private const string Listing = "/api/modules";
    private const string Plain = "wire_view";
    private const string Secret = "wire_manage";
    private const string Linked = "Wire Linked Module";
    private const string Golden = "Wire Golden Module";
    private const string Limits = "Wire Limits Module";
    private const string StatsModule = "Wire Stats Module";
    private const string StatsLimits = "Wire Stats Limits Module";

    private static readonly Lock Gate = new();
    private static readonly List<string> Warnings = [];
    private static WebApplicationFactory<Program>? _host;

    private readonly IntegrationTestFixture _factory;
    private readonly ModuleCallers _callers;

    public ModuleScreenWireTests(IntegrationTestFixture factory)
    {
        _factory = factory;
        _callers = new ModuleCallers(factory);
    }

    private sealed class WireModule(string name, string prefix, params ModuleScreen[] screens) : IBarakoModule
    {
        public string Name => name;
        public string? ConsoleRoutePrefix => prefix;
        public IReadOnlyList<ModuleScreen> ConsoleScreens { get; } = screens;
    }

    private static ModuleScreen Form(string slug, string capability) => new(ModuleScreenKind.Form, slug, slug, capability)
    {
        Fields = [new("key", "string"), new("note", "text")],
        Actions = [new ModuleScreenAction("save", "Save", "POST", "/api/wire-linked/save")],
    };

    private static ModuleScreen Row(string slug, string capability, params ModuleScreenLink[] links) =>
        new(ModuleScreenKind.List, slug, slug, capability)
        {
            Route = "/api/wire-linked/" + slug,
            Fields = [new("key", "string"), new("note", "text")],
            Links = links,
        };

    private static ModuleScreenLink To(string name, string screen) =>
        new(name, name, screen) { Values = [new("key", "key")] };

    private static readonly IBarakoModule[] Modules =
    [
        new WireModule(Linked, "/api/wire-linked",
            Row("board", Plain, To("edit", "edit"), To("secret-link", "secret-form"), To("gone", "ghost")),
            Form("edit", Plain),
            Form("secret-form", Secret)),
        new WireModule(Golden, "/api/wire-golden",
            new ModuleScreen(ModuleScreenKind.List, "reports", "Reports", Plain)
            {
                ContentType = "probe-report",
                Fields = [new("Title", "string", "Report title"), new("Amount", "decimal")],
            },
            new ModuleScreen(ModuleScreenKind.Chart, "sales", "Sales", Plain)
            {
                Route = "/api/wire-golden/sales",
                ChartType = ModuleScreenChartType.Line,
                XField = "month",
                Fields = [new("month", "string"), new("revenue", "money")],
                Series = [new ModuleScreenSeries("revenue", "Revenue", "PHP")],
                Order = 1,
            },
            new ModuleScreen(ModuleScreenKind.Table, "ledger", "Ledger", Plain)
            {
                Route = "/api/wire-golden/ledger",
                Fields = [new("account", "string"), new("debit", "money")],
                TotalsFields = ["debit"],
                Order = 2,
            },
            new ModuleScreen(ModuleScreenKind.Form, "settle", "Settle", Plain)
            {
                Fields = [new("note", "text")],
                Actions = [new ModuleScreenAction("settle", "Settle now", "POST", "/api/wire-golden/settle")],
                Order = 3,
            }),
        new WireModule(Limits, "/api/wire-limits", LimitScreens()),
        new WireModule(StatsModule, "/api/wire-stats",
            new ModuleScreen(ModuleScreenKind.Stats, "traffic", "Traffic", Plain)
            {
                Route = "/api/wire-stats/traffic",
                Fields = [new("visitors", "int"), new("visitorsPrevious", "int"), new("bounceRate", "decimal")],
                Stats =
                [
                    new ModuleScreenStat("visitors", "  Visitors ", null, "visitorsPrevious", ModuleScreenGoodWhen.Up),
                    new ModuleScreenStat("bounceRate", "Bounce rate", "%", null, ModuleScreenGoodWhen.Down),
                ],
            },
            new ModuleScreen(ModuleScreenKind.List, "rows", "Rows", Plain)
            {
                Route = "/api/wire-stats/rows",
                Fields = [new("visitors", "int")],
                Order = 1,
            },
            new ModuleScreen(ModuleScreenKind.Stats, "secret-traffic", "Secret traffic", Secret)
            {
                Route = "/api/wire-stats/secret-numbers",
                Fields = [new("hiddenCount", "int")],
                Stats = [new ModuleScreenStat("hiddenCount", "Hidden count")],
                Order = 2,
            }),
        new WireModule(StatsLimits, "/api/wire-stats-limits", StatsLimitScreen()),
    ];

    private WebApplicationFactory<Program> Host()
    {
        lock (Gate)
        {
            return _host ??= _factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                    services.AddSingleton(ModuleCatalogue.Of(Modules, Modules, Warnings.Add, FieldTypeRegistry.CanonicalName))));
        }
    }

    /// <summary>Twelve screens at every limit: 50 fields, 200 options, 8 parameters, 10 links of 8 values.</summary>
    private static ModuleScreen[] LimitScreens()
    {
        static string Long(string seed, int length) => (seed + new string('x', length))[..length];

        var optionFields = Enumerable.Range(0, 50).Select(i => new ModuleScreenField(
            Long($"field_{i}_", 60), "string", Long("Label", 60))
        {
            Options = i < 4 ? Enumerable.Range(0, 50).Select(o => new ModuleScreenOption(Long($"v{o}_", 40), Long($"Option {o} ", 60))).ToArray() : [],
        }).ToArray();
        var parameters = Enumerable.Range(0, 8).Select(i => new ModuleScreenParameter($"p{i}", "string", Long("Param", 60)) { Default = Long($"d{i}", 40) }).ToArray();

        ModuleScreen Screen(int i, ModuleScreenLink[] links) => new(ModuleScreenKind.List, $"s{i}", Long($"Screen {i} ", 60), Plain)
        {
            Route = $"/api/wire-limits/s{i}",
            Fields = optionFields,
            Parameters = parameters,
            Links = links,
            Order = i,
        };

        var link = (int n) => new ModuleScreenLink($"l{n}", Long($"Link {n} ", 60), "s0")
        {
            Values = Enumerable.Range(0, 8).Select(p => new ModuleScreenLinkValue($"p{p}", optionFields[p].Name)).ToArray(),
        };
        return
        [
            Screen(0, []),
            .. Enumerable.Range(1, 11).Select(i => Screen(i, Enumerable.Range(0, 10).Select(link).ToArray())),
        ];
    }

    /// <summary>One stats screen at every limit: 8 stats with a value and a previous field each, 60 character names, labels and units, 8 parameters.</summary>
    private static ModuleScreen StatsLimitScreen()
    {
        static string Long(string seed, int length) => (seed + new string('x', length))[..length];

        var fields = Enumerable.Range(0, 16).Select(i => new ModuleScreenField(Long($"num_{i}_", 60), "decimal", Long("Label", 60))).ToArray();
        return new ModuleScreen(ModuleScreenKind.Stats, "everything", Long("Everything ", 60), Plain)
        {
            Route = "/api/wire-stats-limits/everything",
            Fields = fields,
            Stats = Enumerable.Range(0, 8)
                .Select(i => new ModuleScreenStat(fields[i * 2].Name, Long("Stat", 60), Long("Unit", 60), fields[(i * 2) + 1].Name, ModuleScreenGoodWhen.Down))
                .ToArray(),
            Parameters = Enumerable.Range(0, 8).Select(i => new ModuleScreenParameter($"p{i}", "string", Long("Param", 60)) { Default = Long($"d{i}", 40) }).ToArray(),
        };
    }

    private static async Task<JsonElement> ModuleOfAsync(HttpClient client, string route, string name)
    {
        var response = await client.GetAsync(route + (route == Listing ? "?pageSize=100" : string.Empty), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return document.RootElement.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == name).Clone();
    }

    private async Task<HttpClient> ViewerAsync() => await _callers.WithCapabilitiesAsync(Host(), SystemCapabilities.ViewModules, Plain);

    private async Task<HttpClient> ManagerAsync() => await _callers.WithCapabilitiesAsync(Host(), SystemCapabilities.ViewModules, Plain, Secret);

    private static string[] LinkTargets(JsonElement module, string screen) =>
        module.GetProperty("screens").EnumerateArray().Single(s => s.GetProperty("slug").GetString() == screen)
            .GetProperty("links").EnumerateArray().Select(l => l.GetProperty("screen").GetString()!).ToArray();

    [Theory]
    [InlineData(Screens)]
    [InlineData(Listing)]
    public async Task A_link_to_a_screen_the_caller_cannot_see_is_absent_and_the_slug_is_not_in_the_body(string route)
    {
        var viewer = await ViewerAsync();

        var response = await viewer.GetAsync(route + "?pageSize=100", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(body);
        var module = document.RootElement.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == Linked);
        LinkTargets(module, "board").Should().Equal("edit");
        body.Should().NotContain("secret-form").And.NotContain("secret-link").And.NotContain(Secret);
    }

    [Theory]
    [InlineData(Screens)]
    [InlineData(Listing)]
    public async Task A_link_to_a_screen_the_caller_can_see_stays_on_both_routes(string route)
    {
        var manager = await ManagerAsync();

        var module = await ModuleOfAsync(manager, route, Linked);

        LinkTargets(module, "board").Should().Equal("edit", "secret-form");
        module.GetProperty("screens").EnumerateArray().Select(s => s.GetProperty("slug").GetString())
            .Should().BeEquivalentTo("board", "edit", "secret-form");
    }

    [Fact]
    public async Task A_link_to_a_screen_the_catalogue_dropped_is_not_on_either_route()
    {
        _ = Host();
        var manager = await ManagerAsync();

        Warnings.Should().Contain(w => w.Contains("'gone'") && w.Contains("'ghost'"));
        foreach (var route in new[] { Screens, Listing })
        {
            var body = (await ModuleOfAsync(manager, route, Linked)).GetRawText();
            body.Should().NotContain("ghost").And.NotContain("\"gone\"");
        }
    }

    [Fact]
    public async Task The_two_routes_send_the_same_links_parameters_and_options()
    {
        var manager = await ManagerAsync();

        foreach (var name in new[] { Linked, Golden, Limits, StatsModule, StatsLimits })
        {
            var routed = await ModuleOfAsync(manager, Screens, name);
            var listed = await ModuleOfAsync(manager, Listing, name);

            routed.GetProperty("screens").GetRawText().Should().Be(listed.GetProperty("screens").GetRawText(), name);
        }
    }

    [Fact]
    public async Task A_screen_with_no_new_members_sends_empty_lists_for_them()
    {
        var client = await ViewerAsync();

        var screens = (await ModuleOfAsync(client, Screens, Golden)).GetProperty("screens").EnumerateArray().ToArray();

        screens.Should().NotBeEmpty();
        foreach (var screen in screens)
        {
            screen.GetProperty("links").GetArrayLength().Should().Be(0);
            screen.GetProperty("parameters").GetArrayLength().Should().Be(0);
            screen.GetProperty("stats").ValueKind.Should().Be(JsonValueKind.Array);
            screen.GetProperty("stats").GetArrayLength().Should().Be(0);
            var fields = screen.GetProperty("fields").EnumerateArray().ToArray();
            fields.Should().NotBeEmpty();
            foreach (var field in fields)
            {
                field.GetProperty("options").GetArrayLength().Should().Be(0);
            }
        }
    }

    private static JsonElement ScreenOf(JsonElement module, string slug) =>
        module.GetProperty("screens").EnumerateArray().Single(s => s.GetProperty("slug").GetString() == slug);

    [Theory]
    [InlineData(Screens)]
    [InlineData(Listing)]
    public async Task The_stats_come_back_on_the_wire_as_field_label_unit_previous_field_and_good_when(string route)
    {
        var viewer = await ViewerAsync();

        var traffic = ScreenOf(await ModuleOfAsync(viewer, route, StatsModule), "traffic");

        traffic.GetProperty("kind").GetString().Should().Be("stats");
        traffic.GetProperty("stats").EnumerateArray().Should().NotBeEmpty();
        traffic.EnumerateObject().Last().Name.Should().Be("stats");
        traffic.GetProperty("stats").GetRawText().Should().Be(
            """[{"field":"visitors","label":"Visitors","unit":null,"previousField":"visitorsPrevious","goodWhen":"up"},"""
          + """{"field":"bounceRate","label":"Bounce rate","unit":"%","previousField":null,"goodWhen":"down"}]""");
    }

    [Theory]
    [InlineData(Screens)]
    [InlineData(Listing)]
    public async Task A_stats_screen_the_caller_cannot_see_is_absent_with_its_route_and_tiles(string route)
    {
        var viewer = await ViewerAsync();
        var manager = await ManagerAsync();

        var response = await viewer.GetAsync(route + "?pageSize=100", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(body);
        var seen = document.RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("name").GetString() == StatsModule).GetProperty("screens").EnumerateArray()
            .Select(s => s.GetProperty("slug").GetString()).ToArray();
        seen.Should().Equal("traffic", "rows");
        body.Should().NotContain("secret-traffic").And.NotContain("secret-numbers").And.NotContain("hiddenCount").And.NotContain("Hidden count");

        var hidden = ScreenOf(await ModuleOfAsync(manager, route, StatsModule), "secret-traffic");
        hidden.GetProperty("route").GetString().Should().Be("/api/wire-stats/secret-numbers");
        hidden.GetProperty("stats").EnumerateArray().Should().ContainSingle().Which.GetProperty("field").GetString().Should().Be("hiddenCount");
    }

    private const string RowsBeforeStats = """
        {"kind":"list","slug":"rows","title":"Rows","contentType":null,"route":"/api/wire-stats/rows",
         "fields":[{"name":"visitors","type":"int","label":null,"options":[]}],
         "actions":[],"order":1,"chartType":null,"xField":null,"series":[],"totalsFields":[],"links":[],"parameters":[]}
        """;

    [Theory]
    [InlineData(Screens)]
    [InlineData(Listing)]
    public async Task A_console_that_does_not_know_the_stats_kind_can_skip_it_and_read_the_rest(string route)
    {
        var viewer = await ViewerAsync();

        var screens = (await ModuleOfAsync(viewer, route, StatsModule)).GetProperty("screens").EnumerateArray().ToArray();

        screens.Select(s => s.GetProperty("kind").GetString()).Should().Equal("stats", "list");
        var rest = screens.Where(s => s.GetProperty("kind").GetString() != "stats").ToArray();
        rest.Should().ContainSingle();
        using var expected = JsonDocument.Parse(RowsBeforeStats);
        IsSubset(expected.RootElement, rest[0], "rows").Should().BeNull();
        rest[0].GetProperty("stats").GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// The compatibility promise: every property the screens carried before slice 2 is still there with
    /// the same value, and the new ones only add. The expected text is what master sent for this module.
    /// </summary>
    [Theory]
    [InlineData(Screens)]
    [InlineData(Listing)]
    public async Task The_old_screen_response_is_a_subset_of_the_new_one(string route)
    {
        var client = await ViewerAsync();
        var actual = (await ModuleOfAsync(client, route, Golden)).GetProperty("screens");
        using var expected = JsonDocument.Parse(GoldenBeforeSlice2);

        expected.RootElement.GetArrayLength().Should().BeGreaterThan(0);
        IsSubset(expected.RootElement, actual, "screens").Should().BeNull();
    }

    private const string GoldenBeforeSlice2 = """
        [
          {"kind":"list","slug":"reports","title":"Reports","contentType":"probe-report","route":null,
           "fields":[{"name":"Title","type":"string","label":"Report title"},{"name":"Amount","type":"decimal","label":null}],
           "actions":[],"order":0,"chartType":null,"xField":null,"series":[],"totalsFields":[]},
          {"kind":"chart","slug":"sales","title":"Sales","contentType":null,"route":"/api/wire-golden/sales",
           "fields":[{"name":"month","type":"string","label":null},{"name":"revenue","type":"money","label":null}],
           "actions":[],"order":1,"chartType":"line","xField":"month",
           "series":[{"field":"revenue","label":"Revenue","unit":"PHP"}],"totalsFields":[]},
          {"kind":"table","slug":"ledger","title":"Ledger","contentType":null,"route":"/api/wire-golden/ledger",
           "fields":[{"name":"account","type":"string","label":null},{"name":"debit","type":"money","label":null}],
           "actions":[],"order":2,"chartType":null,"xField":null,"series":[],"totalsFields":["debit"]},
          {"kind":"form","slug":"settle","title":"Settle","contentType":null,"route":null,
           "fields":[{"name":"note","type":"text","label":null}],
           "actions":[{"name":"settle","label":"Settle now","method":"POST","path":"/api/wire-golden/settle"}],
           "order":3,"chartType":null,"xField":null,"series":[],"totalsFields":[]}
        ]
        """;

    /// <summary>Null when every property of <paramref name="old"/> is in <paramref name="now"/> with an equal value, else where it is not.</summary>
    private static string? IsSubset(JsonElement old, JsonElement now, string path)
    {
        if (old.ValueKind != now.ValueKind)
        {
            return $"{path}: {old.ValueKind} became {now.ValueKind}";
        }

        switch (old.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in old.EnumerateObject())
                {
                    if (!now.TryGetProperty(property.Name, out var value))
                    {
                        return $"{path}.{property.Name} is gone";
                    }

                    var problem = IsSubset(property.Value, value, $"{path}.{property.Name}");
                    if (problem is not null)
                    {
                        return problem;
                    }
                }

                return null;
            case JsonValueKind.Array:
                if (old.GetArrayLength() != now.GetArrayLength())
                {
                    return $"{path}: {old.GetArrayLength()} items became {now.GetArrayLength()}";
                }

                return old.EnumerateArray().Zip(now.EnumerateArray(), (o, n) => (o, n))
                    .Select((pair, i) => IsSubset(pair.o, pair.n, $"{path}[{i}]")).FirstOrDefault(p => p is not null);
            default:
                return old.GetRawText() == now.GetRawText() ? null : $"{path}: {old.GetRawText()} became {now.GetRawText()}";
        }
    }

    [Fact]
    public async Task The_subset_check_fails_when_a_property_is_gone_or_changed()
    {
        using var old = JsonDocument.Parse("""{"a":1,"b":[{"c":"x"}]}""");
        using var removed = JsonDocument.Parse("""{"a":1,"b":[{"d":"x"}]}""");
        using var changed = JsonDocument.Parse("""{"a":2,"b":[{"c":"x"}]}""");
        using var added = JsonDocument.Parse("""{"a":1,"b":[{"c":"x","e":true}],"f":null}""");

        IsSubset(old.RootElement, removed.RootElement, "o").Should().Contain("is gone");
        IsSubset(old.RootElement, changed.RootElement, "o").Should().Contain("became");
        IsSubset(old.RootElement, added.RootElement, "o").Should().BeNull();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_module_at_every_limit_keeps_all_its_screens_and_both_routes_answer_under_a_megabyte()
    {
        _ = Host();
        var manager = await ManagerAsync();

        foreach (var route in new[] { Screens, Listing })
        {
            var response = await manager.GetAsync(route + "?pageSize=100", TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            response.StatusCode.Should().Be(HttpStatusCode.OK, route);
            body.Length.Should().BeLessThan(1_000_000, $"{route} bounds what a module can make it send");
            using var document = JsonDocument.Parse(body);
            var screens = document.RootElement.GetProperty("items").EnumerateArray()
                .Single(i => i.GetProperty("name").GetString() == Limits).GetProperty("screens");
            screens.GetArrayLength().Should().Be(12, "no screen at the limits was dropped");
            screens[1].GetProperty("links").GetArrayLength().Should().Be(10);
            screens[1].GetProperty("parameters").GetArrayLength().Should().Be(8);
            screens[1].GetProperty("fields").EnumerateArray().Sum(f => f.GetProperty("options").GetArrayLength()).Should().Be(200);
        }

        Warnings.Where(w => w.Contains(Limits)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_stats_screen_at_every_limit_is_kept_and_both_routes_answer_under_a_megabyte()
    {
        _ = Host();
        var viewer = await ViewerAsync();

        foreach (var route in new[] { Screens, Listing })
        {
            var response = await viewer.GetAsync(route + "?pageSize=100", TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            response.StatusCode.Should().Be(HttpStatusCode.OK, route);
            body.Length.Should().BeLessThan(1_000_000, route);
            using var document = JsonDocument.Parse(body);
            var screen = ScreenOf(
                document.RootElement.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == StatsLimits).Clone(),
                "everything");
            screen.GetProperty("stats").GetArrayLength().Should().Be(8, "no stat at the limits was dropped");
            screen.GetProperty("stats")[7].GetProperty("label").GetString().Should().HaveLength(60);
            screen.GetProperty("stats")[7].GetProperty("unit").GetString().Should().HaveLength(60);
            screen.GetProperty("fields").GetArrayLength().Should().Be(16);
        }

        Warnings.Where(w => w.Contains(StatsLimits)).Should().BeEmpty();
    }
}
