using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// The rules the catalogue applies to <see cref="ModuleScreenField.Options"/>, the closed list of
/// values and labels a field can carry. A screen that breaks one is dropped with a warning.
/// </summary>
public class ModuleConsoleOptionsTests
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

    private static ModuleScreen WithOptions(string type, params ModuleScreenOption[] options) =>
        new(ModuleScreenKind.List, "all", "All", "view_reports")
        {
            Route = "/api/reports/all",
            Fields = [new ModuleScreenField("title", "string"), new ModuleScreenField("kind", type) { Options = options }],
        };

    private static ModuleScreenOption[] Many(int count) =>
        Enumerable.Range(0, count).Select(i => new ModuleScreenOption($"v{i}", $"Value {i}")).ToArray();

    private static void Dropped(ModuleScreen bad, string reason)
    {
        var (screens, warnings) = Run(bad, WithOptions("string") with { Slug = "good" });

        screens.Should().ContainSingle().Which.Slug.Should().Be("good");
        warnings.Should().ContainSingle().Which.Should().Contain("Reports").And.Contain($"'{bad.Slug}'").And.Contain(reason);
    }

    [Fact]
    public void A_field_with_options_is_kept_with_values_and_labels_in_order()
    {
        var (screens, warnings) = Run(WithOptions("int", new ModuleScreenOption("0", "Asset"), new ModuleScreenOption("2", "Equity"), new ModuleScreenOption("1", "Liability")));

        warnings.Should().BeEmpty();
        var options = screens.Should().ContainSingle().Which.Fields[1].Options;
        options.Should().HaveCount(3);
        options.Select(o => (o.Value, o.Label)).Should().Equal(("0", "Asset"), ("2", "Equity"), ("1", "Liability"));
    }

    [Fact]
    public void A_field_that_declares_no_options_has_an_empty_list()
    {
        var (screens, warnings) = Run(WithOptions("string"));

        warnings.Should().BeEmpty();
        var fields = screens.Should().ContainSingle().Which.Fields;
        fields.Should().NotBeEmpty();
        fields.Should().OnlyContain(f => f.Options.Count == 0);
    }

    [Fact]
    public void Fifty_options_are_kept_and_fifty_one_drop_the_screen()
    {
        var (kept, warnings) = Run(WithOptions("string", Many(50)));
        kept.Should().ContainSingle().Which.Fields[1].Options.Should().HaveCount(50);
        warnings.Should().BeEmpty();

        Dropped(WithOptions("string", Many(51)), "at most 50 options");
    }

    [Fact]
    public void Two_hundred_options_in_a_screen_are_kept_and_the_next_one_drops_it()
    {
        ModuleScreen Screen(int full, int extra) => new(ModuleScreenKind.List, "all", "All", "view_reports")
        {
            Route = "/api/reports/all",
            Fields =
            [
                .. Enumerable.Range(0, full).Select(i => new ModuleScreenField($"f{i}", "string") { Options = Many(50) }),
                new ModuleScreenField("extra", "string") { Options = Many(extra) },
            ],
        };

        var (kept, warnings) = Run(Screen(full: 3, extra: 50));
        kept.Should().ContainSingle().Which.Fields.Sum(f => f.Options.Count).Should().Be(200);
        warnings.Should().BeEmpty();

        Dropped(Screen(full: 4, extra: 1), "at most 200 options");
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789012345678901234567890123456789X")]
    [InlineData("a\nb")]
    [InlineData("a\u202Eb")]
    [InlineData("a\u2028b")]
    public void An_option_value_that_is_empty_too_long_or_holds_a_control_character_drops_the_screen(string value)
        => Dropped(WithOptions("string", new ModuleScreenOption(value, "Label")), "option value");

    [Fact]
    public void An_option_value_with_a_format_character_outside_the_basic_plane_or_ill_formed_text_drops_the_screen()
    {
        string[] pieces = [char.ConvertFromUtf32(0xE0041), "\uD800", "\uDC00", "\uDE00\uD83D"];

        pieces.Should().HaveCount(4);
        foreach (var piece in pieces)
        {
            Dropped(WithOptions("string", new ModuleScreenOption("a" + piece + "b", "Label")), "option value");
        }
    }

    [Fact]
    public void An_option_value_of_forty_characters_is_kept()
    {
        var (screens, warnings) = Run(WithOptions("string", new ModuleScreenOption(new string('a', 40), "Label")));

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("x\u202Ey")]
    [InlineData("Line\nbreak")]
    public void An_option_label_outside_one_to_sixty_plain_characters_drops_the_screen(string label)
        => Dropped(WithOptions("string", new ModuleScreenOption("a", label)), "option label");

    [Fact]
    public void An_option_label_of_sixty_one_characters_drops_the_screen()
        => Dropped(WithOptions("string", new ModuleScreenOption("a", new string('x', 61))), "option label");

    [Fact]
    public void A_value_used_twice_in_one_field_drops_the_screen_and_the_match_is_ordinal()
    {
        Dropped(WithOptions("string", new ModuleScreenOption("a", "One"), new ModuleScreenOption("a", "Two")), "appears twice");

        var (screens, warnings) = Run(WithOptions("string", new ModuleScreenOption("a", "Lower"), new ModuleScreenOption("A", "Upper")));
        warnings.Should().BeEmpty("a and A are two values, since the console matches them ordinal");
        screens.Should().ContainSingle().Which.Fields[1].Options.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("string")]
    [InlineData("int")]
    [InlineData("choice")]
    [InlineData("Integer")]
    public void Options_on_a_string_int_or_choice_field_are_kept(string type)
    {
        var (screens, warnings) = Run(WithOptions(type, new ModuleScreenOption("1", "One")));

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle().Which.Fields[1].Options.Should().ContainSingle();
    }

    [Theory]
    [InlineData("bool")]
    [InlineData("money")]
    [InlineData("array")]
    [InlineData("datetime")]
    public void Options_on_any_type_but_string_int_or_choice_drop_the_screen(string type)
        => Dropped(WithOptions(type, new ModuleScreenOption("1", "One")), "is not one of string, int, choice");

    [Theory]
    [InlineData("1.5")]
    [InlineData("x")]
    [InlineData("01")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    public void An_int_field_with_a_value_that_is_not_an_integer_drops_the_screen(string value)
        => Dropped(WithOptions("int", new ModuleScreenOption(value, "Label")), "must be an integer");

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("42")]
    public void An_int_field_with_integer_values_is_kept(string value)
    {
        var (screens, warnings) = Run(WithOptions("int", new ModuleScreenOption(value, "Label")));

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle();
    }

    [Fact]
    public void A_series_or_totals_field_with_options_drops_the_screen_and_an_x_field_may_have_them()
    {
        var chart = new ModuleScreen(ModuleScreenKind.Chart, "sales", "Sales", "view_reports")
        {
            Route = "/api/reports/sales",
            ChartType = ModuleScreenChartType.Bar,
            XField = "region",
            Fields =
            [
                new ModuleScreenField("region", "int") { Options = [new("1", "North"), new("2", "South")] },
                new ModuleScreenField("revenue", "money"),
            ],
            Series = [new ModuleScreenSeries("revenue")],
        };
        var (kept, warnings) = Run(chart);
        warnings.Should().BeEmpty("the x field of a chart may carry options");
        kept.Should().ContainSingle().Which.Fields[0].Options.Should().HaveCount(2);

        var plotted = chart with
        {
            Fields = [chart.Fields[0], new ModuleScreenField("revenue", "int") { Options = [new("1", "One")] }],
        };
        Dropped(plotted, "plotted or totaled");

        var table = new ModuleScreen(ModuleScreenKind.Table, "all", "Ledger", "view_reports")
        {
            Route = "/api/reports/ledger",
            Fields = [new ModuleScreenField("debit", "int") { Options = [new("1", "One")] }],
            TotalsFields = ["debit"],
        };
        Dropped(table, "plotted or totaled");
    }

    [Fact]
    public void Option_labels_are_trimmed()
    {
        var (screens, _) = Run(WithOptions("string", new ModuleScreenOption("a", "  Padded  ")));

        screens.Should().ContainSingle().Which.Fields[1].Options.Should().ContainSingle().Which.Label.Should().Be("Padded");
    }

    [Fact]
    public void The_limits_are_the_ones_the_docs_state()
    {
        ModuleCatalogue.MaxScreenOptionsPerList.Should().Be(50);
        ModuleCatalogue.MaxScreenOptions.Should().Be(200);
        ModuleCatalogue.MaxScreenOptionValueLength.Should().Be(40);
        ModuleCatalogue.MaxScreenParameters.Should().Be(8);
        ModuleCatalogue.MaxScreenLinks.Should().Be(10);
    }
}
