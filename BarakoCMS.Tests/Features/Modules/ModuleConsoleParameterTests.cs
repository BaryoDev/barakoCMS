using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// The rules the catalogue applies to <see cref="ModuleScreen.Parameters"/>. A screen that breaks one
/// is dropped with a warning naming the module, the screen and the reason.
/// </summary>
public class ModuleConsoleParameterTests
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

    private static ModuleScreen WithParameters(params ModuleScreenParameter[] parameters) =>
        new(ModuleScreenKind.List, "all", "All", "view_reports")
        {
            Route = "/api/reports/all",
            Fields = [new ModuleScreenField("title", "string")],
            Parameters = parameters,
        };

    private static ModuleScreenParameter P(string name, string type = "string") => new(name, type);

    private static void Dropped(ModuleScreen bad, string reason)
    {
        var (screens, warnings) = Run(bad, WithParameters() with { Slug = "good" });

        screens.Should().ContainSingle().Which.Slug.Should().Be("good");
        warnings.Should().ContainSingle().Which.Should().Contain("Reports").And.Contain($"'{bad.Slug}'").And.Contain(reason);
    }

    [Fact]
    public void The_parameter_types_are_the_closed_set_the_console_draws()
        => ModuleScreenParameterType.All.Should().Equal("string", "int", "date", "bool");

    [Fact]
    public void A_parameter_of_each_type_is_kept_with_its_default_and_choices()
    {
        var (screens, warnings) = Run(WithParameters(
            new ModuleScreenParameter("asOf", "date", "As of") { Default = "2026-02-28" },
            new ModuleScreenParameter("range", "string", "Range") { Default = "7d", Choices = [new("24h", "24 hours"), new("7d", "7 days")] },
            new ModuleScreenParameter("level", "int") { Default = "-3", Choices = [new("-3", "Low"), new("5", "High")] },
            new ModuleScreenParameter("archived", "bool") { Default = "false" },
            new ModuleScreenParameter("free", "string")));

        warnings.Should().BeEmpty();
        var kept = screens.Should().ContainSingle().Which.Parameters;
        kept.Select(p => p.Name).Should().Equal("asOf", "range", "level", "archived", "free");
        kept[0].Default.Should().Be("2026-02-28");
        kept[1].Choices.Select(c => (c.Value, c.Label)).Should().Equal(("24h", "24 hours"), ("7d", "7 days"));
        kept[2].Default.Should().Be("-3");
        kept[3].Type.Should().Be("bool");
        kept[4].Default.Should().BeNull();
    }

    [Fact]
    public void A_screen_that_declares_none_has_an_empty_list()
    {
        var (screens, warnings) = Run(WithParameters());

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle().Which.Parameters.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ModuleScreenKind.List)]
    [InlineData(ModuleScreenKind.Detail)]
    public void A_list_or_detail_with_a_route_takes_parameters(string kind)
    {
        var (screens, warnings) = Run(WithParameters(P("q")) with { Kind = kind });

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle().Which.Parameters.Should().ContainSingle();
    }

    [Fact]
    public void A_chart_and_a_table_take_parameters()
    {
        var chart = new ModuleScreen(ModuleScreenKind.Chart, "sales", "Sales", "view_reports")
        {
            Route = "/api/reports/sales",
            ChartType = ModuleScreenChartType.Line,
            XField = "month",
            Fields = [new("month", "string"), new("revenue", "money")],
            Series = [new ModuleScreenSeries("revenue")],
            Parameters = [P("year", "int")],
        };
        var table = new ModuleScreen(ModuleScreenKind.Table, "ledger", "Ledger", "view_reports")
        {
            Route = "/api/reports/ledger",
            Fields = [new("debit", "money")],
            TotalsFields = ["debit"],
            Parameters = [P("site")],
        };

        var (screens, warnings) = Run(chart, table);

        warnings.Should().BeEmpty();
        screens.Should().HaveCount(2).And.OnlyContain(s => s.Parameters.Count == 1);
    }

    [Fact]
    public void A_form_or_a_content_type_screen_with_a_parameter_drops_the_screen()
    {
        Dropped(new ModuleScreen(ModuleScreenKind.Form, "all", "All", "view_reports")
        {
            Fields = [new("note", "text")],
            Actions = [new ModuleScreenAction("save", "Save", "POST", "/api/reports/save")],
            Parameters = [P("q")],
        }, "needs a route to send parameters to");

        Dropped(WithParameters(P("q")) with { Route = null, ContentType = "report" }, "needs a route to send parameters to");
    }

    [Fact]
    public void Eight_parameters_are_kept_and_nine_drop_the_screen()
    {
        ModuleScreenParameter[] Many(int n) => Enumerable.Range(0, n).Select(i => P($"p{i}")).ToArray();

        var (kept, warnings) = Run(WithParameters(Many(8)));
        kept.Should().ContainSingle().Which.Parameters.Should().HaveCount(8);
        warnings.Should().BeEmpty();

        Dropped(WithParameters(Many(9)), "at most 8 parameters");
    }

    [Theory]
    [InlineData("page")]
    [InlineData("PAGESIZE")]
    [InlineData("pageSize")]
    [InlineData("sortOrder")]
    [InlineData("sortBy")]
    [InlineData("skip")]
    [InlineData("take")]
    [InlineData("Access_Token")]
    public void A_parameter_named_like_paging_or_access_token_drops_the_screen_in_any_case(string name)
        => Dropped(WithParameters(P(name)), "reserved");

    [Theory]
    [InlineData("")]
    [InlineData("1abc")]
    [InlineData("a-b")]
    [InlineData("a b")]
    public void A_parameter_name_outside_the_field_name_pattern_drops_the_screen(string name)
        => Dropped(WithParameters(P(name)), "parameter name");

    [Fact]
    public void A_parameter_name_used_twice_ignoring_case_drops_the_screen()
        => Dropped(WithParameters(P("site"), P("SITE")), "appears twice");

    [Fact]
    public void A_parameter_named_like_a_placeholder_in_the_screens_route_drops_the_screen()
        => Dropped(WithParameters(P("ID")) with { Route = "/api/reports/{id}/lines" }, "placeholder");

    [Fact]
    public void A_parameter_of_a_type_outside_the_set_drops_the_screen()
        => Dropped(WithParameters(P("a", "datetime")), "must be one of string, int, date, bool");

    [Theory]
    [InlineData("date", "2026-02-30")]
    [InlineData("date", "2026-2-3")]
    [InlineData("date", "2026-02-28T00:00")]
    [InlineData("int", "1.5")]
    [InlineData("int", "1234567890")]
    [InlineData("int", "+1")]
    [InlineData("int", "")]
    [InlineData("bool", "yes")]
    [InlineData("bool", "True")]
    [InlineData("string", "")]
    [InlineData("string", ".lead")]
    public void A_default_that_does_not_fit_the_type_drops_the_screen(string type, string value)
        => Dropped(WithParameters(new ModuleScreenParameter("a", type) { Default = value }), "does not fit");

    [Theory]
    [InlineData("a&b")]
    [InlineData("a=b")]
    [InlineData("a#b")]
    [InlineData("a%20b")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("\"x")]
    [InlineData("a?b")]
    public void A_default_or_choice_value_with_a_query_character_drops_the_screen(string value)
    {
        Dropped(WithParameters(new ModuleScreenParameter("a", "string") { Default = value }), "does not fit");
        Dropped(WithParameters(new ModuleScreenParameter("a", "string") { Choices = [new(value, "Label")] }), "does not fit");
    }

    [Fact]
    public void A_default_outside_the_choices_drops_the_screen()
    {
        Dropped(WithParameters(new ModuleScreenParameter("a", "string") { Default = "z", Choices = [new("x", "X"), new("y", "Y")] }), "not one of its choices");

        var (kept, warnings) = Run(WithParameters(new ModuleScreenParameter("a", "string") { Default = "y", Choices = [new("x", "X"), new("y", "Y")] }));
        warnings.Should().BeEmpty();
        kept.Should().ContainSingle();
    }

    [Theory]
    [InlineData("date")]
    [InlineData("bool")]
    public void Choices_on_a_date_or_bool_parameter_drop_the_screen(string type)
        => Dropped(WithParameters(new ModuleScreenParameter("a", type) { Choices = [new(type == "bool" ? "true" : "2026-01-01", "One")] }), "is not string or int");

    [Fact]
    public void Fifty_choices_are_kept_and_fifty_one_drop_the_screen()
    {
        ModuleScreenOption[] Many(int n) => Enumerable.Range(0, n).Select(i => new ModuleScreenOption($"v{i}", $"Value {i}")).ToArray();

        var (kept, warnings) = Run(WithParameters(new ModuleScreenParameter("a", "string") { Choices = Many(50) }));
        kept.Should().ContainSingle();
        warnings.Should().BeEmpty();

        Dropped(WithParameters(new ModuleScreenParameter("a", "string") { Choices = Many(51) }), "at most 50 choices");
    }

    [Fact]
    public void Choices_count_in_the_two_hundred_options_of_a_screen()
    {
        ModuleScreenOption[] Many(int n, string tag) => Enumerable.Range(0, n).Select(i => new ModuleScreenOption($"{tag}{i}", $"Value {i}")).ToArray();
        ModuleScreen Screen(int extra) => WithParameters(
            new ModuleScreenParameter("a", "string") { Choices = Many(50, "a") },
            new ModuleScreenParameter("b", "string") { Choices = Many(50, "b") },
            new ModuleScreenParameter("c", "string") { Choices = Many(50, "c") }) with
        {
            Fields = [new("title", "string") { Options = Many(extra, "t") }],
        };

        var (kept, warnings) = Run(Screen(50));
        kept.Should().ContainSingle();
        warnings.Should().BeEmpty();

        Dropped(Screen(51) with { Fields = [new("title", "string") { Options = Many(50, "t") }, new("more", "string") { Options = Many(1, "m") }] }, "at most 200 options");
    }

    [Fact]
    public void A_choice_value_used_twice_or_a_choice_that_does_not_fit_an_int_drops_the_screen()
    {
        Dropped(WithParameters(new ModuleScreenParameter("a", "string") { Choices = [new("x", "One"), new("x", "Two")] }), "appears twice");
        Dropped(WithParameters(new ModuleScreenParameter("a", "int") { Choices = [new("x", "One")] }), "does not fit");
    }

    [Fact]
    public void A_required_parameter_with_no_default_is_kept()
    {
        var (screens, warnings) = Run(WithParameters(new ModuleScreenParameter("site", "string") { Required = true }));

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle().Which.Parameters.Should().ContainSingle().Which.Required.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("x\u202Ey")]
    [InlineData("Line\nbreak")]
    public void A_parameter_label_outside_one_to_sixty_plain_characters_drops_the_screen(string label)
        => Dropped(WithParameters(new ModuleScreenParameter("a", "string", label)), "label of parameter");

    [Fact]
    public void Parameter_and_choice_labels_are_trimmed()
    {
        var (screens, _) = Run(WithParameters(new ModuleScreenParameter("a", "string", "  Range ") { Choices = [new("x", "  X  ")] }));

        var parameter = screens.Should().ContainSingle().Which.Parameters.Should().ContainSingle().Which;
        parameter.Label.Should().Be("Range");
        parameter.Choices.Should().ContainSingle().Which.Label.Should().Be("X");
    }

    [Theory]
    [InlineData("string", 40, true)]
    [InlineData("string", 41, false)]
    [InlineData("int", 9, true)]
    [InlineData("int", 10, false)]
    public void A_default_is_kept_at_the_length_limit_and_dropped_one_past_it(string type, int length, bool kept)
    {
        var value = type == "int" ? new string('7', length) : new string('a', length);
        var screen = WithParameters(new ModuleScreenParameter("a", type) { Default = value });

        if (kept)
        {
            var (screens, warnings) = Run(screen);
            warnings.Should().BeEmpty();
            screens.Should().ContainSingle().Which.Parameters.Single().Default.Should().Be(value);
        }
        else
        {
            Dropped(screen, "does not fit");
        }
    }
}
