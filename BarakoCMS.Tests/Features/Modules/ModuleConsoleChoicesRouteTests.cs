using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// The rules on <see cref="ModuleScreenParameter.ChoicesRoute"/>, a parameter whose choices a route of
/// the module answers at run time. Kept apart from the other parameter tests, since the member may be
/// taken out before 6.0.0.
/// </summary>
public class ModuleConsoleChoicesRouteTests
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

    private static ModuleScreen WithParameter(ModuleScreenParameter parameter) =>
        new(ModuleScreenKind.List, "all", "All", "view_reports")
        {
            Route = "/api/reports/all",
            Fields = [new ModuleScreenField("title", "string")],
            Parameters = [parameter],
        };

    private static ModuleScreenParameter Site(string? route = "/api/reports/sites", string type = "string") =>
        new("site", type) { ChoicesRoute = route };

    private static void Dropped(ModuleScreenParameter bad, string reason)
    {
        var (screens, warnings) = Run(WithParameter(bad), WithParameter(new ModuleScreenParameter("q", "string")) with { Slug = "good" });

        screens.Should().ContainSingle().Which.Slug.Should().Be("good");
        warnings.Should().ContainSingle().Which.Should().Contain("Reports").And.Contain("'all'").And.Contain(reason);
    }

    [Theory]
    [InlineData("string")]
    [InlineData("int")]
    public void A_string_or_int_parameter_keeps_its_choices_route(string type)
    {
        var (screens, warnings) = Run(WithParameter(Site(type: type)));

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle().Which.Parameters.Should().ContainSingle().Which.ChoicesRoute.Should().Be("/api/reports/sites");
    }

    [Fact]
    public void A_parameter_with_no_choices_route_has_none()
    {
        var (screens, _) = Run(WithParameter(Site(route: null)));

        screens.Should().ContainSingle().Which.Parameters.Single().ChoicesRoute.Should().BeNull();
    }

    [Theory]
    [InlineData("date")]
    [InlineData("bool")]
    public void A_date_or_bool_parameter_with_a_choices_route_drops_the_screen(string type)
        => Dropped(Site(type: type), "is not string or int");

    [Fact]
    public void A_parameter_with_both_choices_and_a_choices_route_drops_the_screen()
        => Dropped(Site() with { Choices = [new("a", "A")] }, "both choices and a choices route");

    [Theory]
    [InlineData("/api/other/sites")]
    [InlineData("/api/reportsx/sites")]
    [InlineData("/api/auth/sites")]
    [InlineData("sites")]
    [InlineData("https://example.com/api/reports/sites")]
    [InlineData("//example.com/api/reports/sites")]
    [InlineData("/api/reports/../sites")]
    public void A_choices_route_outside_the_module_prefix_or_not_a_plain_path_drops_the_screen(string route)
        => Dropped(Site(route), "choices route");

    [Theory]
    [InlineData("/api/reports/sites?x=1")]
    [InlineData("/api/reports/sites#frag")]
    public void A_choices_route_with_a_query_or_fragment_drops_the_screen(string route)
        => Dropped(Site(route), "choices route");

    [Fact]
    public void A_choices_route_with_a_placeholder_drops_the_screen()
        => Dropped(Site("/api/reports/{id}/sites"), "placeholder");

    [Fact]
    public void A_default_is_kept_with_a_choices_route_and_is_not_checked_against_a_list_but_still_against_the_type()
    {
        var (kept, warnings) = Run(WithParameter(Site() with { Default = "main" }));
        warnings.Should().BeEmpty();
        kept.Should().ContainSingle().Which.Parameters.Single().Default.Should().Be("main");

        Dropped(Site(type: "int") with { Default = "main" }, "does not fit");
    }

    [Fact]
    public void A_choices_route_is_not_counted_in_the_two_hundred_options_of_a_screen()
    {
        var parameters = Enumerable.Range(0, 8).Select(i => new ModuleScreenParameter($"p{i}", "string") { ChoicesRoute = "/api/reports/sites" }).ToArray();
        var fields = Enumerable.Range(0, 4).Select(i => new ModuleScreenField($"f{i}", "string")
        {
            Options = Enumerable.Range(0, 50).Select(o => new ModuleScreenOption($"v{o}", $"Value {o}")).ToArray(),
        }).ToArray();

        var (screens, warnings) = Run(WithParameter(Site()) with { Parameters = parameters, Fields = fields });

        warnings.Should().BeEmpty("200 field options and eight choices routes are within the budget");
        screens.Should().ContainSingle();
    }

    [Fact]
    public void A_link_can_pass_a_value_to_a_parameter_that_has_a_choices_route()
    {
        var target = WithParameter(Site()) with { Slug = "sites-board" };
        var from = new ModuleScreen(ModuleScreenKind.List, "all", "All", "view_reports")
        {
            Route = "/api/reports/all",
            Fields = [new("site", "string")],
            Links = [new ModuleScreenLink("open", "Open", "sites-board") { Values = [new("site", "site")] }],
        };

        var (screens, warnings) = Run(from, target);

        warnings.Should().BeEmpty();
        screens.Single(s => s.Slug == "all").Links.Should().ContainSingle();
    }

    [Fact]
    public void The_wire_summary_carries_the_route_or_null_for_a_parameter_without_one()
    {
        var (screens, _) = Run(WithParameter(Site()) with { Parameters = [Site(), Site(route: null) with { Name = "plain" }] });

        var summary = barakoCMS.Features.Modules.List.ModuleScreenSummary.From(screens.Single(), 0, new HashSet<string>());
        var json = System.Text.Json.JsonSerializer.SerializeToElement(summary, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        var parameters = json.GetProperty("parameters").EnumerateArray().ToArray();
        parameters[0].GetProperty("choicesRoute").GetString().Should().Be("/api/reports/sites");
        parameters[1].GetProperty("choicesRoute").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }
}
