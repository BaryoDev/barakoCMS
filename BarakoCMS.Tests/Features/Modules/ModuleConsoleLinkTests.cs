using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// The rules the catalogue applies to <see cref="ModuleScreen.Links"/>. The rules that hold for one
/// screen drop the screen. The rules that need the module's other screens drop only the link.
/// </summary>
public class ModuleConsoleLinkTests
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

    private static readonly ModuleScreenField[] RowFields = [new("key", "string"), new("title", "string")];

    private static ModuleScreen Form(string slug = "edit") => new(ModuleScreenKind.Form, slug, "Edit", "view_reports")
    {
        Fields = [new("key", "string"), new("title", "string")],
        Actions = [new ModuleScreenAction("save", "Save", "POST", "/api/reports/save")],
    };

    private static ModuleScreen Report(string slug = "report") => new(ModuleScreenKind.List, slug, "Report", "view_reports")
    {
        Route = "/api/reports/report",
        Fields = [new("title", "string")],
        Parameters = [new ModuleScreenParameter("key", "string")],
    };

    private static ModuleScreen List(string slug = "all", params ModuleScreenLink[] links) =>
        new(ModuleScreenKind.List, slug, "All", "view_reports")
        {
            Route = "/api/reports/all",
            Fields = RowFields,
            Links = links,
        };

    private static ModuleScreenLink ToForm(string name = "edit", string screen = "edit") =>
        new(name, "Edit", screen) { Values = [new("key", "key"), new("title", "title")] };

    private static void ScreenDropped(ModuleScreen bad, string reason)
    {
        var (screens, warnings) = Run(bad, Form());

        screens.Should().ContainSingle().Which.Slug.Should().Be("edit");
        warnings.Should().ContainSingle().Which.Should().Contain("Reports").And.Contain($"'{bad.Slug}'").And.Contain(reason);
    }

    private static void LinkDropped(ModuleScreenLink link, string reason, params ModuleScreen[] others)
    {
        var (screens, warnings) = Run([List("all", link), .. others]);

        var kept = screens.Single(s => s.Slug == "all");
        kept.Links.Should().BeEmpty("the broken link is dropped and the screen stays");
        warnings.Should().ContainSingle().Which.Should().Contain("Reports").And.Contain("'all'").And.Contain($"'{link.Name}'").And.Contain(reason);
    }

    [Fact]
    public void An_old_module_that_sets_none_of_the_new_members_lists_with_empty_links_and_parameters()
    {
        var (screens, warnings) = Run(List());

        warnings.Should().BeEmpty();
        var kept = screens.Should().ContainSingle().Which;
        kept.Links.Should().BeEmpty();
        kept.Parameters.Should().BeEmpty();
        kept.Fields.Should().NotBeEmpty();
        kept.Fields.Should().OnlyContain(f => f.Options.Count == 0);
    }

    [Fact]
    public void A_link_to_another_screen_of_the_module_is_kept_whatever_the_declaration_order()
    {
        var link = ToForm();

        var (before, w1) = Run(List("all", link), Form());
        var (after, w2) = Run(Form(), List("all", link));

        w1.Should().BeEmpty();
        w2.Should().BeEmpty();
        before.Single(s => s.Slug == "all").Links.Should().ContainSingle().Which.Should().Be(link);
        after.Single(s => s.Slug == "all").Links.Should().ContainSingle().Which.Values.Select(v => (v.Target, v.Field))
            .Should().Equal(("key", "key"), ("title", "title"));
    }

    [Fact]
    public void A_table_takes_links()
    {
        var table = new ModuleScreen(ModuleScreenKind.Table, "ledger", "Ledger", "view_reports")
        {
            Route = "/api/reports/ledger",
            Fields = [new("key", "string"), new("debit", "money")],
            TotalsFields = ["debit"],
            Links = [new ModuleScreenLink("open", "Open", "report") { Values = [new("key", "key")] }],
        };

        var (screens, warnings) = Run(table, Report());

        warnings.Should().BeEmpty();
        screens.Single(s => s.Slug == "ledger").Links.Should().ContainSingle();
    }

    [Fact]
    public void A_link_on_a_form_detail_or_chart_drops_the_screen()
    {
        var link = new ModuleScreenLink("go", "Go", "report");
        ScreenDropped(Form("bad") with { Links = [link] }, "takes no links");
        ScreenDropped(List("bad") with { Kind = ModuleScreenKind.Detail, Links = [link] }, "takes no links");
        ScreenDropped(new ModuleScreen(ModuleScreenKind.Chart, "bad", "Bad", "view_reports")
        {
            Route = "/api/reports/sales",
            ChartType = ModuleScreenChartType.Line,
            XField = "month",
            Fields = [new("month", "string"), new("revenue", "money")],
            Series = [new ModuleScreenSeries("revenue")],
            Links = [link],
        }, "takes no links");
    }

    [Fact]
    public void Ten_links_are_kept_and_eleven_drop_the_screen()
    {
        ModuleScreenLink[] Many(int n) => Enumerable.Range(0, n).Select(i => new ModuleScreenLink($"l{i}", "Go", "edit")).ToArray();

        var (kept, warnings) = Run(List("all", Many(10)), Form());
        warnings.Should().BeEmpty();
        kept.Single(s => s.Slug == "all").Links.Should().HaveCount(10);

        ScreenDropped(List("bad", Many(11)), "at most 10 links");
    }

    [Theory]
    [InlineData("Bad Name")]
    [InlineData("")]
    [InlineData("-lead")]
    [InlineData("UPPER")]
    public void A_link_name_outside_the_pattern_drops_the_screen(string name)
        => ScreenDropped(List("bad", new ModuleScreenLink(name, "Go", "edit")), "link name");

    [Fact]
    public void A_link_name_used_twice_drops_the_screen()
        => ScreenDropped(List("bad", ToForm("go"), ToForm("go")), "appears twice");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("x\u202Ey")]
    public void A_link_label_outside_one_to_sixty_plain_characters_drops_the_screen(string label)
        => ScreenDropped(List("bad", new ModuleScreenLink("go", label, "edit")), "label of link");

    [Theory]
    [InlineData("")]
    [InlineData("Bad Slug")]
    [InlineData("../x")]
    public void A_link_screen_that_is_not_a_slug_drops_the_screen(string screen)
        => ScreenDropped(List("bad", new ModuleScreenLink("go", "Go", screen)), "must be a slug");

    [Fact]
    public void Fifty_values_are_kept_and_fifty_one_drop_the_screen()
    {
        var wide = new ModuleScreen(ModuleScreenKind.List, "all", "All", "view_reports")
        {
            Route = "/api/reports/all",
            Fields = Enumerable.Range(0, 50).Select(i => new ModuleScreenField($"f{i}", "string")).ToArray(),
        };
        ModuleScreenLink Link(int n) => new("go", "Go", "edit") { Values = Enumerable.Range(0, n).Select(i => new ModuleScreenLinkValue($"t{i}", $"f{i % 50}")).ToArray() };
        var targets = Form() with { Fields = Enumerable.Range(0, 50).Select(i => new ModuleScreenField($"t{i}", "string")).ToArray() };

        var (kept, warnings) = Run(wide with { Links = [Link(50)] }, targets);
        warnings.Should().BeEmpty();
        kept.Single(s => s.Slug == "all").Links.Should().ContainSingle().Which.Values.Should().HaveCount(50);

        ScreenDropped(wide with { Slug = "bad", Links = [Link(51)] }, "at most 50 values");
    }

    [Fact]
    public void A_link_value_whose_field_is_not_a_field_of_its_screen_drops_the_screen()
        => ScreenDropped(List("bad", new ModuleScreenLink("go", "Go", "edit") { Values = [new("key", "missing")] }), "is not one of the screen's fields");

    [Fact]
    public void A_link_value_target_used_twice_in_one_link_drops_the_screen()
        => ScreenDropped(List("bad", new ModuleScreenLink("go", "Go", "edit") { Values = [new("key", "key"), new("KEY", "title")] }), "appears twice in link");

    [Theory]
    [InlineData("")]
    [InlineData("1x")]
    [InlineData("a-b")]
    public void A_link_value_target_outside_the_field_name_pattern_drops_the_screen(string target)
        => ScreenDropped(List("bad", new ModuleScreenLink("go", "Go", "edit") { Values = [new(target, "key")] }), "value target");

    [Fact]
    public void A_link_to_a_screen_that_does_not_exist_is_dropped_with_a_warning_and_the_screen_stays()
        => LinkDropped(ToForm("go", "ghost"), "'ghost' is not a kept screen of this module");

    [Fact]
    public void A_link_to_a_screen_the_catalogue_dropped_is_dropped_with_a_warning_and_the_screen_stays()
    {
        var (screens, warnings) = Run(List("all", ToForm()), Form() with { Kind = "nope" });

        screens.Single().Links.Should().BeEmpty();
        warnings.Should().HaveCount(2);
        warnings.Last().Should().Contain("link 'edit'").And.Contain("not a kept screen of this module");
    }

    [Fact]
    public void A_link_to_its_own_screen_is_dropped()
        => LinkDropped(ToForm("self", "all"), "its own screen");

    [Fact]
    public void A_link_to_a_form_naming_a_target_that_is_not_one_of_its_fields_is_dropped()
        => LinkDropped(
            new ModuleScreenLink("go", "Go", "edit") { Values = [new("missing", "key")] },
            "'missing' is not a field of the screen 'edit'",
            Form());

    [Fact]
    public void A_link_to_another_kind_naming_a_target_that_is_not_one_of_its_parameters_is_dropped()
    {
        LinkDropped(
            new ModuleScreenLink("go", "Go", "report") { Values = [new("title", "key")] },
            "'title' is not a parameter of the screen 'report'",
            Report());

        var (kept, warnings) = Run(List("all", new ModuleScreenLink("go", "Go", "report") { Values = [new("key", "key")] }), Report());
        warnings.Should().BeEmpty();
        kept.Single(s => s.Slug == "all").Links.Should().ContainSingle();
    }

    [Fact]
    public void A_link_with_no_values_to_a_form_is_kept()
    {
        var (screens, warnings) = Run(List("all", new ModuleScreenLink("new", "New", "edit")), Form());

        warnings.Should().BeEmpty();
        screens.Single(s => s.Slug == "all").Links.Should().ContainSingle().Which.Values.Should().BeEmpty();
    }

    [Fact]
    public void Only_the_broken_link_is_dropped_and_the_others_stay_in_order()
    {
        var (screens, warnings) = Run(List("all", ToForm("one"), ToForm("two", "ghost"), ToForm("three")), Form());

        warnings.Should().ContainSingle().Which.Should().Contain("'two'");
        screens.Single(s => s.Slug == "all").Links.Select(l => l.Name).Should().Equal("one", "three");
    }

    [Fact]
    public void Link_labels_are_trimmed()
    {
        var (screens, _) = Run(List("all", new ModuleScreenLink("go", "  Open  ", "edit")), Form());

        screens.Single(s => s.Slug == "all").Links.Should().ContainSingle().Which.Label.Should().Be("Open");
    }

    [Fact]
    public void The_twelve_screen_cap_is_applied_before_links_are_checked()
    {
        var screens = Enumerable.Range(0, 12).Select(i => List($"s{i}")).ToList();
        screens[0] = List("s0", new ModuleScreenLink("go", "Go", "s12"));
        screens.Add(List("s12"));

        var (kept, warnings) = Run([.. screens]);

        kept.Should().HaveCount(12);
        kept.Single(s => s.Slug == "s0").Links.Should().BeEmpty("the thirteenth screen was dropped by the cap");
        warnings.Should().HaveCount(2);
    }

    [Fact]
    public void A_link_whose_values_are_null_is_a_link_with_no_values_and_the_host_is_not_stopped()
    {
        var (screens, warnings) = Run(List("all", new ModuleScreenLink("new", "New", "edit") { Values = null! }), Form());

        warnings.Should().BeEmpty();
        screens.Single(s => s.Slug == "all").Links.Should().ContainSingle().Which.Values.Should().BeEmpty();
    }

    [Fact]
    public void A_null_value_inside_a_link_drops_the_screen_and_does_not_throw()
        => ScreenDropped(List("bad", new ModuleScreenLink("go", "Go", "edit") { Values = [null!] }), "value target");
}
