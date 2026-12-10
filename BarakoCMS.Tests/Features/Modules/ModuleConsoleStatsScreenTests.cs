using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// The rules the catalogue applies to the <c>stats</c> screen kind. The module's route computes every
/// number, so the descriptor is checked only for naming real, numeric fields the route can return,
/// each used once. Every rule has one test that names it, and each test asserts the warning names the
/// module, the screen and the rule, so removing one rule alone turns its test red.
/// </summary>
public class ModuleConsoleStatsScreenTests
{
    private sealed class ScreenModule(params ModuleScreen[] screens) : IBarakoModule
    {
        public string Name => "Reports";
        public string? ConsoleRoutePrefix => "/api/reports";
        public IReadOnlyList<ModuleScreen> ConsoleScreens { get; } = screens;
    }

    private static (IReadOnlyList<ModuleScreen> Screens, List<string> Warnings) Run(params ModuleScreen[] screens)
    {
        var warnings = new List<string>();
        var module = new ScreenModule(screens);
        var entry = ModuleCatalogue.Of([module], [module], warnings.Add, FieldTypeRegistry.CanonicalName).Entries.Single();
        return (entry.Screens, warnings);
    }

    private static ModuleScreenField[] StatFields() =>
    [
        new("visitors", "int"),
        new("visitorsPrevious", "Integer"),
        new("bounceRate", "decimal"),
        new("revenue", "money"),
        new("source", "string"),
    ];

    private static ModuleScreen Stats(string slug = "traffic") => new(ModuleScreenKind.Stats, slug, "Traffic", "view_reports")
    {
        Route = "/api/reports/traffic",
        Fields = StatFields(),
        Stats =
        [
            new ModuleScreenStat("visitors", "Visitors", null, "visitorsPrevious", ModuleScreenGoodWhen.Up),
            new ModuleScreenStat("bounceRate", "Bounce rate", "%", null, ModuleScreenGoodWhen.Down),
        ],
    };

    private static ModuleScreen WithStats(params ModuleScreenStat[] stats) => Stats("bad") with { Stats = stats };

    private static void DroppedFor(ModuleScreen bad, params string[] reasons)
    {
        var (screens, warnings) = Run(bad, Stats("good"));

        screens.Should().ContainSingle().Which.Slug.Should().Be("good");
        var warning = warnings.Should().ContainSingle().Which;
        warning.Should().Contain("Reports").And.Contain($"'{bad.Slug}'");
        foreach (var reason in reasons)
        {
            warning.Should().Contain(reason);
        }
    }

    private static void Kept(ModuleScreen screen)
    {
        var (screens, warnings) = Run(screen);

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle().Which.Slug.Should().Be(screen.Slug);
    }

    [Fact]
    public void The_stats_kind_is_last_and_good_when_is_up_or_down()
    {
        ModuleScreenKind.All.Should().Equal("list", "form", "detail", "chart", "table", "stats");
        ModuleScreenKind.Stats.Should().Be("stats");
        ModuleScreenGoodWhen.All.Should().Equal("up", "down");
    }

    [Fact]
    public void A_stats_screen_with_a_route_numeric_fields_and_one_to_eight_stats_is_kept()
    {
        var (screens, warnings) = Run(Stats() with
        {
            Stats =
            [
                new ModuleScreenStat("visitors", "  Visitors  ", " people ", "visitorsPrevious", "up"),
                new ModuleScreenStat("revenue"),
            ],
        });

        warnings.Should().BeEmpty();
        var stats = screens.Should().ContainSingle().Which;
        stats.Kind.Should().Be("stats");
        stats.Route.Should().Be("/api/reports/traffic");
        stats.Fields.Select(f => f.Type).Should().Equal("int", "int", "decimal", "money", "string");
        stats.Stats.Should().HaveCount(2);
        stats.Stats[0].Should().Be(new ModuleScreenStat("visitors", "Visitors", "people", "visitorsPrevious", "up"));
        stats.Stats[1].Should().Be(new ModuleScreenStat("revenue"));
    }

    [Fact]
    public void A_stats_screen_without_a_route_drops_the_screen()
    {
        DroppedFor(Stats("bad") with { Route = null }, "needs a route");
        DroppedFor(Stats("bad") with { Route = null, ContentType = "traffic" }, "needs a route");
    }

    [Fact]
    public void A_stats_route_outside_the_prefix_drops_the_screen()
        => DroppedFor(Stats("bad") with { Route = "/api/other/traffic" }, "outside the module's route prefix");

    [Theory]
    [InlineData("/api/reports/{id}/traffic")]
    [InlineData("/api/reports/{visitors}")]
    public void A_stats_route_with_a_placeholder_drops_the_screen(string route)
        => DroppedFor(Stats("bad") with { Route = route }, "placeholder");

    [Fact]
    public void A_stats_screen_without_a_field_drops_the_screen()
        => DroppedFor(Stats("bad") with { Fields = [] }, "at least one field");

    [Fact]
    public void A_stats_screen_without_a_stat_drops_the_screen()
        => DroppedFor(Stats("bad") with { Stats = [] }, "at least one stat");

    [Fact]
    public void Eight_stats_are_kept_and_nine_drop_the_screen()
    {
        ModuleScreenField[] fields = [.. Enumerable.Range(1, 9).Select(i => new ModuleScreenField($"v{i}", "int"))];
        ModuleScreenStat[] Take(int n) => [.. fields.Take(n).Select(f => new ModuleScreenStat(f.Name))];

        var (kept, warnings) = Run(Stats("eight") with { Fields = fields, Stats = Take(8) });
        warnings.Should().BeEmpty();
        kept.Should().ContainSingle().Which.Stats.Should().HaveCount(8);

        DroppedFor(Stats("nine") with { Fields = fields, Stats = Take(9) }, "at most 8 stats");
    }

    [Theory]
    [InlineData("profit")]
    [InlineData("Visitors")]
    [InlineData("")]
    [InlineData(null)]
    public void A_stat_naming_an_unknown_field_drops_the_screen(string? field)
        => DroppedFor(WithStats(new ModuleScreenStat(field!)), "stat field", "is not one of the screen's fields");

    [Fact]
    public void A_null_stat_drops_only_its_screen_and_the_modules_other_screens_stay()
    {
        DroppedFor(Stats("bad") with { Stats = [null!] }, "a stat must name a field");
        DroppedFor(Stats("bad") with { Stats = [new ModuleScreenStat("visitors"), null!] }, "a stat must name a field");
    }

    [Theory]
    [InlineData("string")]
    [InlineData("bool")]
    [InlineData("datetime")]
    [InlineData("text")]
    public void A_stat_naming_a_non_numeric_field_drops_the_screen(string type)
        => DroppedFor(
            Stats("bad") with { Fields = [new("visitors", type)], Stats = [new ModuleScreenStat("visitors")] },
            "stat field", "must be a numeric field");

    [Fact]
    public void A_stat_field_is_numeric_exactly_when_the_field_type_registry_says_so()
    {
        FieldTypeRegistry.AllowedTypeNames.Should().NotBeEmpty();
        foreach (var type in FieldTypeRegistry.AllowedTypeNames)
        {
            var (screens, _) = Run(Stats("probe") with { Fields = [new("visitors", type)], Stats = [new ModuleScreenStat("visitors")] });

            screens.Any().Should().Be(FieldTypeRegistry.IsNumericType(type), $"a {type} stat is kept only when {type} is numeric");
        }
    }

    [Theory]
    [InlineData("profit")]
    [InlineData("VisitorsPrevious")]
    [InlineData("")]
    public void A_previous_field_that_is_not_a_field_drops_the_screen(string previous)
        => DroppedFor(WithStats(new ModuleScreenStat("visitors", PreviousField: previous)), "previous field", "is not one of the screen's fields");

    [Fact]
    public void A_previous_field_that_is_not_numeric_drops_the_screen()
        => DroppedFor(WithStats(new ModuleScreenStat("visitors", PreviousField: "source")), "previous field", "must be a numeric field");

    [Fact]
    public void A_previous_field_that_is_the_stat_field_drops_the_screen()
        => DroppedFor(WithStats(new ModuleScreenStat("visitors", PreviousField: "visitors")), "previous field", "same field as its value");

    [Fact]
    public void A_field_used_by_two_stats_or_as_both_value_and_previous_drops_the_screen()
    {
        DroppedFor(WithStats(new ModuleScreenStat("visitors"), new ModuleScreenStat("visitors")), "more than one stat");
        DroppedFor(WithStats(new ModuleScreenStat("visitors"), new ModuleScreenStat("revenue", PreviousField: "visitors")), "more than one stat");
        DroppedFor(WithStats(new ModuleScreenStat("visitors", PreviousField: "visitorsPrevious"), new ModuleScreenStat("revenue", PreviousField: "visitorsPrevious")), "more than one stat");
        DroppedFor(WithStats(new ModuleScreenStat("visitors", PreviousField: "visitorsPrevious"), new ModuleScreenStat("visitorsPrevious")), "more than one stat");
    }

    [Fact]
    public void A_stat_field_with_options_drops_the_screen_and_options_on_another_field_do_not()
    {
        ModuleScreenOption[] options = [new("1", "One"), new("2", "Two")];
        ModuleScreenField[] Fields(string withOptions) =>
        [
            new("visitors", "int") { Options = withOptions == "visitors" ? options : [] },
            new("visitorsPrevious", "int") { Options = withOptions == "visitorsPrevious" ? options : [] },
            new("rank", "int") { Options = withOptions == "rank" ? options : [] },
        ];
        var stat = new ModuleScreenStat("visitors", PreviousField: "visitorsPrevious");

        Kept(Stats("ok") with { Fields = Fields("rank"), Stats = [stat] });
        DroppedFor(Stats("bad") with { Fields = Fields("visitors"), Stats = [stat] }, "stat field", "can not have options");
        DroppedFor(Stats("bad") with { Fields = Fields("visitorsPrevious"), Stats = [stat] }, "previous field", "can not have options");
    }

    [Theory]
    [InlineData("Up")]
    [InlineData("sideways")]
    [InlineData("")]
    [InlineData("UP")]
    public void A_good_when_outside_up_and_down_drops_the_screen(string goodWhen)
        => DroppedFor(WithStats(new ModuleScreenStat("visitors", GoodWhen: goodWhen)), "good when");

    [Fact]
    public void A_good_when_of_up_down_or_nothing_is_kept()
    {
        var (screens, warnings) = Run(Stats() with
        {
            Stats =
            [
                new ModuleScreenStat("visitors", GoodWhen: "up"),
                new ModuleScreenStat("bounceRate", GoodWhen: "down"),
                new ModuleScreenStat("revenue", GoodWhen: null),
            ],
        });

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle().Which.Stats.Select(s => s.GoodWhen).Should().Equal("up", "down", null);
    }

    [Theory]
    [InlineData("a label with a \u0007 bell", null)]
    [InlineData("abc\u202Edef", null)]
    [InlineData(null, "a unit with a \u202E mark")]
    [InlineData("", null)]
    [InlineData(null, "")]
    [InlineData("   ", null)]
    public void A_stat_label_or_unit_empty_or_with_unsafe_characters_drops_the_screen(string? label, string? unit)
        => DroppedFor(WithStats(new ModuleScreenStat("visitors", label, unit)), "label and unit");

    [Fact]
    public void A_stat_label_and_unit_of_sixty_characters_are_kept_and_sixty_one_drop_the_screen()
    {
        var sixty = new string('a', 60);

        var (kept, warnings) = Run(WithStats(new ModuleScreenStat("visitors", sixty, sixty)));
        warnings.Should().BeEmpty();
        var stat = kept.Should().ContainSingle().Which.Stats.Should().ContainSingle().Which;
        stat.Label.Should().HaveLength(60);
        stat.Unit.Should().HaveLength(60);

        DroppedFor(WithStats(new ModuleScreenStat("visitors", sixty + "a")), "label and unit");
        DroppedFor(WithStats(new ModuleScreenStat("visitors", null, sixty + "a")), "label and unit");
    }

    [Fact]
    public void Any_other_kind_that_sets_stats_drops_the_screen()
    {
        ModuleScreenField[] fields = [new("visitors", "int")];
        ModuleScreenStat[] stats = [new("visitors")];
        ModuleScreen[] others =
        [
            new(ModuleScreenKind.List, "rows", "Rows", "view_reports") { Route = "/api/reports/rows", Fields = fields },
            new(ModuleScreenKind.Form, "note", "Note", "view_reports") { ContentType = "report", Fields = fields },
            new(ModuleScreenKind.Detail, "one", "One", "view_reports") { Route = "/api/reports/one", Fields = fields },
            new(ModuleScreenKind.Chart, "sales", "Sales", "view_reports")
            {
                Route = "/api/reports/sales",
                ChartType = ModuleScreenChartType.Line,
                XField = "visitors",
                Fields = fields,
                Series = [new ModuleScreenSeries("visitors")],
            },
            new(ModuleScreenKind.Table, "ledger", "Ledger", "view_reports")
            {
                Route = "/api/reports/ledger",
                Fields = fields,
                TotalsFields = ["visitors"],
            },
        ];

        var (kept, warnings) = Run(others);
        warnings.Should().BeEmpty();
        kept.Select(s => s.Kind).Should().Equal("list", "form", "detail", "chart", "table");

        foreach (var other in others)
        {
            DroppedFor(other with { Stats = stats }, "takes no stats");
        }
    }

    [Fact]
    public void A_stats_screen_that_sets_chart_type_series_or_totals_drops_the_screen()
    {
        DroppedFor(Stats("bad") with { ChartType = "line" }, "a stats screen takes no chart type");
        DroppedFor(Stats("bad") with { XField = "visitors" }, "a stats screen takes no chart type");
        DroppedFor(Stats("bad") with { Series = [new ModuleScreenSeries("visitors")] }, "a stats screen takes no chart type");
        DroppedFor(Stats("bad") with { TotalsFields = ["visitors"] }, "a stats screen takes no totals fields");
    }

    [Fact]
    public void A_stats_screen_that_sets_links_drops_the_screen()
    {
        var link = new ModuleScreenLink("open", "Open", "other");
        var other = new ModuleScreen(ModuleScreenKind.List, "other", "Other", "view_reports")
        {
            Route = "/api/reports/other",
            Fields = [new ModuleScreenField("visitors", "int")],
        };

        var (screens, warnings) = Run(Stats("bad") with { Links = [link] }, other);

        screens.Should().ContainSingle().Which.Slug.Should().Be("other");
        warnings.Should().ContainSingle().Which.Should().Contain("Reports").And.Contain("'bad'").And.Contain("takes no links");
    }

    [Fact]
    public void A_stats_screen_may_declare_parameters_and_actions()
    {
        var (screens, warnings) = Run(Stats() with
        {
            Parameters = [new ModuleScreenParameter("from", "date", "From") { Default = "2026-01-01" }],
            Actions = [new ModuleScreenAction("refresh", "Refresh", "POST", "/api/reports/refresh")],
        });

        warnings.Should().BeEmpty();
        var stats = screens.Should().ContainSingle().Which;
        stats.Parameters.Should().ContainSingle().Which.Name.Should().Be("from");
        stats.Actions.Should().ContainSingle().Which.Name.Should().Be("refresh");
        stats.Stats.Should().NotBeEmpty();
    }

    [Fact]
    public void A_list_can_link_to_a_stats_screen_through_its_parameters()
    {
        var list = new ModuleScreen(ModuleScreenKind.List, "sites", "Sites", "view_reports")
        {
            Route = "/api/reports/sites",
            Fields = [new ModuleScreenField("site", "string")],
            Links = [new ModuleScreenLink("traffic", "Traffic", "traffic") { Values = [new("site", "site")] }],
        };
        var stats = Stats() with { Parameters = [new ModuleScreenParameter("site", "string")] };

        var (screens, warnings) = Run(list, stats);

        warnings.Should().BeEmpty();
        screens.Single(s => s.Slug == "sites").Links.Should().ContainSingle();
    }

    [Fact]
    public void A_stats_screen_counts_against_the_twelve_screen_cap_the_last_kept_and_the_next_dropped()
    {
        ModuleScreen[] Lists(int count) => [.. Enumerable.Range(1, count).Select(i =>
            new ModuleScreen(ModuleScreenKind.List, $"rows-{i}", $"Rows {i}", "view_reports")
            {
                Route = $"/api/reports/rows-{i}",
                Fields = [new ModuleScreenField("visitors", "int")],
            })];

        var (kept, warnings) = Run([.. Lists(11), Stats("twelfth")]);
        warnings.Should().BeEmpty();
        kept.Should().HaveCount(12);
        kept.Select(s => s.Slug).Should().Contain("twelfth");

        var (capped, capWarnings) = Run([.. Lists(12), Stats("thirteenth")]);
        capped.Should().HaveCount(12);
        capped.Select(s => s.Slug).Should().NotContain("thirteenth");
        capWarnings.Should().ContainSingle().Which.Should().Contain("Reports").And.Contain("'thirteenth'").And.Contain("at most 12 screens");
    }

    [Fact]
    public void A_stats_screen_counts_against_the_two_hundred_option_cap_the_last_kept_and_the_next_dropped()
    {
        ModuleScreenField OptionField(string name, int count) => new(name, "string")
        {
            Options = [.. Enumerable.Range(1, count).Select(i => new ModuleScreenOption($"v{i}", $"Option {i}"))],
        };
        ModuleScreenField[] Fields(params ModuleScreenField[] options) => [new("visitors", "int"), .. options];
        ModuleScreenField[] Full() => [OptionField("a", 50), OptionField("b", 50), OptionField("c", 50), OptionField("d", 50)];
        var stat = new ModuleScreenStat("visitors");

        var (kept, warnings) = Run(Stats("two-hundred") with { Fields = Fields(Full()), Stats = [stat] });
        warnings.Should().BeEmpty();
        kept.Should().ContainSingle().Which.Fields.Sum(f => f.Options.Count).Should().Be(200);

        DroppedFor(
            Stats("two-hundred-one") with { Fields = Fields([.. Full(), OptionField("e", 1)]), Stats = [stat] },
            "at most 200 options");
    }

    [Fact]
    public void A_stats_list_set_to_null_is_read_as_no_stats()
    {
        var list = new ModuleScreen(ModuleScreenKind.List, "rows", "Rows", "view_reports")
        {
            Route = "/api/reports/rows",
            Fields = [new ModuleScreenField("visitors", "int")],
            Stats = null!,
        };

        var (screens, warnings) = Run(list, Stats("bad") with { Stats = null! });

        screens.Should().ContainSingle().Which.Stats.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("'bad'").And.Contain("at least one stat");
    }
}
