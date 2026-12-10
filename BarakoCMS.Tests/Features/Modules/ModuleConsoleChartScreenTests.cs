using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// The rules the catalogue applies to the <c>chart</c> and <c>table</c> screen kinds. The module's
/// route computes the aggregates, so the descriptor is checked only for naming real, numeric fields
/// the route can return.
/// </summary>
public class ModuleConsoleChartScreenTests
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

    private static ModuleScreenField[] ChartFields() =>
        [new("month", "string"), new("revenue", "money", "Revenue"), new("orders", "Integer")];

    private static ModuleScreen Chart(string slug = "sales") => new(ModuleScreenKind.Chart, slug, "Sales", "view_reports")
    {
        Route = "/api/reports/sales",
        ChartType = ModuleScreenChartType.Line,
        XField = "month",
        Fields = ChartFields(),
        Series = [new ModuleScreenSeries("revenue", "Revenue", "PHP")],
    };

    private static ModuleScreen Table(string slug = "ledger") => new(ModuleScreenKind.Table, slug, "Ledger", "view_reports")
    {
        Route = "/api/reports/ledger",
        Fields = [new("account", "string"), new("debit", "money"), new("credit", "decimal"), new("count", "int")],
        TotalsFields = ["debit", "credit"],
    };

    private static void DroppedFor(ModuleScreen bad, string reason)
    {
        var (screens, warnings) = Run(bad, Chart("good"));

        screens.Should().ContainSingle().Which.Slug.Should().Be("good");
        warnings.Should().ContainSingle().Which.Should().Contain("Reports").And.Contain($"'{bad.Slug}'").And.Contain(reason);
    }

    [Fact]
    public void The_kinds_and_chart_types_are_the_closed_sets_the_console_draws()
    {
        ModuleScreenKind.All.Should().Equal("list", "form", "detail", "chart", "table", "stats");
        ModuleScreenChartType.All.Should().Equal("line", "bar", "pie", "donut");
    }

    [Theory]
    [InlineData(ModuleScreenChartType.Line)]
    [InlineData(ModuleScreenChartType.Bar)]
    [InlineData(ModuleScreenChartType.Pie)]
    [InlineData(ModuleScreenChartType.Donut)]
    public void A_valid_chart_of_each_type_is_kept_with_its_parameters(string type)
    {
        var (screens, warnings) = Run(Chart() with { ChartType = type, Series = [new ModuleScreenSeries("revenue", "  Revenue  ", " PHP ")] });

        warnings.Should().BeEmpty();
        var chart = screens.Should().ContainSingle().Which;
        chart.ChartType.Should().Be(type);
        chart.XField.Should().Be("month");
        chart.Series.Should().ContainSingle().Which.Should().Be(new ModuleScreenSeries("revenue", "Revenue", "PHP"));
        chart.Fields.Select(f => f.Type).Should().Equal("string", "money", "int");
    }

    [Fact]
    public void A_line_chart_takes_several_series_and_a_pie_or_donut_takes_one()
    {
        var two = new[] { new ModuleScreenSeries("revenue"), new ModuleScreenSeries("orders", null, "pcs") };

        var (kept, warnings) = Run(Chart("lines") with { Series = two });
        warnings.Should().BeEmpty();
        kept.Should().ContainSingle().Which.Series.Should().HaveCount(2);

        DroppedFor(Chart("pie") with { ChartType = "pie", Series = two }, "takes one series");
        DroppedFor(Chart("donut") with { ChartType = "donut", Series = two }, "takes one series");
    }

    [Theory]
    [InlineData("area")]
    [InlineData("Line")]
    [InlineData("")]
    [InlineData(null)]
    public void A_chart_with_an_unknown_or_missing_chart_type_is_dropped(string? type)
        => DroppedFor(Chart("bad") with { ChartType = type }, "chart type");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("week")]
    [InlineData("Month")]
    public void A_chart_with_no_x_field_or_one_that_is_not_a_field_is_dropped(string? x)
        => DroppedFor(Chart("bad") with { XField = x }, "x field");

    [Fact]
    public void A_chart_without_a_series_is_dropped()
        => DroppedFor(Chart("bad") with { Series = [] }, "at least one series");

    [Theory]
    [InlineData("profit")]
    [InlineData("Revenue")]
    [InlineData("")]
    public void A_chart_series_that_is_not_one_of_the_fields_is_dropped(string field)
        => DroppedFor(Chart("bad") with { Series = [new ModuleScreenSeries(field)] }, "is not one of the screen's fields");

    [Theory]
    [InlineData("string")]
    [InlineData("bool")]
    [InlineData("datetime")]
    [InlineData("text")]
    public void A_chart_series_over_a_field_that_is_not_numeric_is_dropped(string type)
        => DroppedFor(
            Chart("bad") with { Fields = [new("month", "string"), new("revenue", type)] },
            "must be a numeric field");

    [Fact]
    public void A_chart_series_is_numeric_exactly_when_the_field_type_registry_says_so()
    {
        FieldTypeRegistry.AllowedTypeNames.Should().NotBeEmpty();
        foreach (var type in FieldTypeRegistry.AllowedTypeNames)
        {
            var (screens, _) = Run(Chart("probe") with { Fields = [new("month", "string"), new("revenue", type)] });

            screens.Any().Should().Be(FieldTypeRegistry.IsNumericType(type), $"a {type} series is kept only when {type} is numeric");
        }
    }

    [Fact]
    public void A_chart_repeating_a_series_field_is_dropped()
        => DroppedFor(Chart("bad") with { Series = [new ModuleScreenSeries("revenue"), new ModuleScreenSeries("revenue")] }, "appears twice");

    [Fact]
    public void Eight_series_are_kept_and_nine_drop_the_chart()
    {
        ModuleScreenField[] fields = [new("month", "string"), .. Enumerable.Range(1, 9).Select(i => new ModuleScreenField($"v{i}", "int"))];
        ModuleScreenSeries[] Take(int n) => [.. fields.Skip(1).Take(n).Select(f => new ModuleScreenSeries(f.Name))];

        var (kept, warnings) = Run(Chart("eight") with { Fields = fields, Series = Take(8) });
        warnings.Should().BeEmpty();
        kept.Should().ContainSingle();

        DroppedFor(Chart("nine") with { Fields = fields, Series = Take(9) }, "at most 8 series");
    }

    [Theory]
    [InlineData("a label with a \u0007 bell", null)]
    [InlineData(null, "a unit with a \u202E mark")]
    [InlineData("", null)]
    public void A_series_label_or_unit_with_unsafe_characters_or_empty_drops_the_chart(string? label, string? unit)
        => DroppedFor(Chart("bad") with { Series = [new ModuleScreenSeries("revenue", label, unit)] }, "label and unit");

    [Fact]
    public void A_chart_needs_a_route_and_one_outside_the_prefix_is_dropped()
    {
        DroppedFor(Chart("bad") with { Route = null }, "needs a route");
        DroppedFor(Chart("bad") with { Route = null, ContentType = "report" }, "needs a route");
        DroppedFor(Chart("bad") with { Route = "/api/other/sales" }, "outside the module's route prefix");
        DroppedFor(Chart("bad") with { Route = "/api/reports/../sales" }, "the route");
    }

    [Theory]
    [InlineData("/api/reports/{id}/sales")]
    [InlineData("/api/reports/{month}")]
    public void A_chart_or_table_route_with_a_placeholder_is_dropped(string route)
    {
        DroppedFor(Chart("bad") with { Route = route }, "placeholder");
        DroppedFor(Table("bad") with { Route = route }, "placeholder");
    }

    [Fact]
    public void A_series_label_and_unit_of_sixty_characters_pass_and_sixty_one_drop_the_chart()
    {
        var sixty = new string('a', 60);
        var (kept, warnings) = Run(Chart("ok") with { Series = [new ModuleScreenSeries("revenue", sixty, sixty)] });

        warnings.Should().BeEmpty();
        kept.Should().ContainSingle().Which.Series.Single().Label.Should().HaveLength(60);

        DroppedFor(Chart("label") with { Series = [new ModuleScreenSeries("revenue", sixty + "a")] }, "label and unit");
        DroppedFor(Chart("unit") with { Series = [new ModuleScreenSeries("revenue", null, sixty + "a")] }, "label and unit");
    }

    [Fact]
    public void A_series_label_with_a_right_to_left_override_is_dropped()
        => DroppedFor(Chart("bad") with { Series = [new ModuleScreenSeries("revenue", "abc\u202Edef")] }, "label and unit");

    [Fact]
    public void A_form_or_detail_carrying_chart_or_totals_parameters_is_dropped()
    {
        var form = new ModuleScreen(ModuleScreenKind.Form, "note", "Note", "view_reports")
        {
            ContentType = "report",
            Fields = [new ModuleScreenField("amount", "money")],
        };
        var detail = new ModuleScreen(ModuleScreenKind.Detail, "one", "One", "view_reports")
        {
            Route = "/api/reports/one",
            Fields = [new ModuleScreenField("amount", "money")],
        };

        var (kept, warnings) = Run(form, detail);
        warnings.Should().BeEmpty();
        kept.Should().HaveCount(2, "the same screens without the parameters are valid");

        DroppedFor(form with { ChartType = "line" }, "takes no chart type");
        DroppedFor(form with { XField = "amount" }, "takes no chart type");
        DroppedFor(form with { Series = [new ModuleScreenSeries("amount")] }, "takes no chart type");
        DroppedFor(form with { TotalsFields = ["amount"] }, "takes no totals fields");
        DroppedFor(detail with { ChartType = "line" }, "takes no chart type");
        DroppedFor(detail with { TotalsFields = ["amount"] }, "takes no totals fields");
    }

    [Fact]
    public void A_chart_without_fields_is_dropped()
        => DroppedFor(Chart("bad") with { Fields = [] }, "at least one field");

    [Fact]
    public void A_valid_table_is_kept_with_its_totals_fields()
    {
        var (screens, warnings) = Run(Table());

        warnings.Should().BeEmpty();
        var table = screens.Should().ContainSingle().Which;
        table.Kind.Should().Be("table");
        table.TotalsFields.Should().Equal("debit", "credit");
        table.Fields.Select(f => f.Name).Should().Equal("account", "debit", "credit", "count");
    }

    [Fact]
    public void A_table_without_totals_fields_is_dropped()
        => DroppedFor(Table("bad") with { TotalsFields = [] }, "at least one totals field");

    [Theory]
    [InlineData("balance")]
    [InlineData("Debit")]
    [InlineData("")]
    public void A_table_totals_field_that_is_not_one_of_the_fields_is_dropped(string name)
        => DroppedFor(Table("bad") with { TotalsFields = ["debit", name] }, "is not one of the screen's fields");

    [Fact]
    public void A_table_totals_field_that_is_not_numeric_is_dropped()
        => DroppedFor(Table("bad") with { TotalsFields = ["account"] }, "must be a numeric field");

    [Fact]
    public void A_table_repeating_a_totals_field_is_dropped()
        => DroppedFor(Table("bad") with { TotalsFields = ["debit", "debit"] }, "appears twice");

    [Fact]
    public void A_table_needs_a_route_and_one_outside_the_prefix_is_dropped()
    {
        DroppedFor(Table("bad") with { Route = null }, "needs a route");
        DroppedFor(Table("bad") with { Route = null, ContentType = "ledger" }, "needs a route");
        DroppedFor(Table("bad") with { Route = "/api/other/ledger" }, "outside the module's route prefix");
    }

    [Fact]
    public void A_table_without_fields_is_dropped()
        => DroppedFor(Table("bad") with { Fields = [], TotalsFields = ["debit"] }, "at least one field");

    [Fact]
    public void Chart_parameters_on_a_kind_that_does_not_take_them_drop_the_screen()
    {
        var list = new ModuleScreen(ModuleScreenKind.List, "rows", "Rows", "view_reports")
        {
            Route = "/api/reports/rows",
            Fields = [new ModuleScreenField("amount", "money")],
        };

        DroppedFor(list with { ChartType = "line" }, "takes no chart type");
        DroppedFor(list with { XField = "amount" }, "takes no chart type");
        DroppedFor(list with { Series = [new ModuleScreenSeries("amount")] }, "takes no chart type");
        DroppedFor(list with { TotalsFields = ["amount"] }, "takes no totals fields");
        DroppedFor(Chart("bad") with { TotalsFields = ["revenue"] }, "takes no totals fields");
        DroppedFor(Table("bad") with { ChartType = "bar" }, "takes no chart type");
    }

    [Fact]
    public void A_chart_and_a_table_sit_among_the_other_kinds_without_changing_them()
    {
        var list = new ModuleScreen(ModuleScreenKind.List, "rows", "Rows", "view_reports")
        {
            ContentType = "report",
            Fields = [new ModuleScreenField("Title", "string")],
        };

        var (screens, warnings) = Run(list, Chart(), Table());

        warnings.Should().BeEmpty();
        screens.Select(s => s.Kind).Should().Equal("list", "chart", "table");
        screens[0].ChartType.Should().BeNull();
        screens[0].Series.Should().BeEmpty();
        screens[0].TotalsFields.Should().BeEmpty();
    }
}
