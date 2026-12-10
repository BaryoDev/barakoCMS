using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// The rules the catalogue applies to <see cref="IBarakoModule.ConsoleScreens"/>. A broken screen is
/// dropped with a warning naming the module and the reason, and the module's other screens and
/// cards still show.
/// </summary>
public class ModuleConsoleScreenTests
{
    private sealed class ScreenModule(string? prefix, ConsoleCard[] cards, params ModuleScreen[]? screens) : IBarakoModule
    {
        public string Name => "Reports";
        public string? ConsoleRoutePrefix => prefix;
        public IReadOnlyList<ConsoleCard> ConsoleCards { get; } = cards;
        public IReadOnlyList<ModuleScreen> ConsoleScreens { get; } = screens!;
    }

    private const string Prefix = "/api/reports";

    private static ModuleCatalogueEntry Build(ScreenModule module, List<string> warnings, bool enabled = true)
        => ModuleCatalogue.Of([module], enabled ? [module] : [], warnings.Add, FieldTypeRegistry.CanonicalName).Entries.Single();

    private static (IReadOnlyList<ModuleScreen> Screens, List<string> Warnings) Run(params ModuleScreen[] screens)
    {
        var warnings = new List<string>();
        return (Build(new ScreenModule(Prefix, [], screens), warnings).Screens, warnings);
    }

    private static ModuleScreen Good(string slug = "all", string capability = "view_reports") =>
        new(ModuleScreenKind.List, slug, "All reports", capability)
        {
            ContentType = "report",
            Fields = [new ModuleScreenField("Title", "string")],
        };

    private static ModuleScreen WithRoute(string route) => Good() with { ContentType = null, Route = route };

    private static ModuleScreen WithAction(string method, string path) => new(ModuleScreenKind.Form, "settle", "Settle", "view_reports")
    {
        Fields = [new ModuleScreenField("Note", "text"), new ModuleScreenField("id", "string"), new ModuleScreenField("line", "string")],
        Actions = [new ModuleScreenAction("settle", "Settle", method, path)],
    };

    [Fact]
    public void A_module_that_declares_nothing_has_no_screens_and_no_warning()
    {
        var warnings = new List<string>();

        var entry = Build(new ScreenModule(null, []), warnings);

        entry.Screens.Should().BeEmpty();
        warnings.Should().BeEmpty();
    }

    private sealed class ThrowingPrefixModule : IBarakoModule
    {
        public string Name => "Reports";
        public string? ConsoleRoutePrefix => throw new InvalidOperationException("no prefix today");
    }

    [Fact]
    public void An_enabled_module_with_a_valid_prefix_reports_it_on_its_entry()
    {
        var entry = Build(new ScreenModule(Prefix, [], Good()), []);

        entry.ConsoleRoutePrefix.Should().Be(Prefix);
    }

    [Fact]
    public void A_disabled_module_reports_no_prefix_even_when_it_declares_a_valid_one()
    {
        var entry = Build(new ScreenModule(Prefix, [], Good()), [], enabled: false);

        entry.Enabled.Should().BeFalse();
        entry.ConsoleRoutePrefix.Should().BeNull();
    }

    [Theory]
    [InlineData("/api/auth/x")]
    [InlineData("/API/Auth/x")]
    [InlineData("reports")]
    [InlineData("/reports")]
    [InlineData("/api/")]
    [InlineData("/api/reports?x=1")]
    public void An_enabled_module_with_an_invalid_prefix_reports_null(string prefix)
    {
        var entry = Build(new ScreenModule(prefix, [], Good()), []);

        entry.ConsoleRoutePrefix.Should().BeNull();
    }

    [Fact]
    public void A_module_whose_prefix_getter_throws_reports_null_and_the_catalogue_still_builds()
    {
        var module = new ThrowingPrefixModule();

        var catalogue = ModuleCatalogue.Of([module], [module], null, FieldTypeRegistry.CanonicalName);

        catalogue.Entries.Should().ContainSingle().Which.ConsoleRoutePrefix.Should().BeNull();
    }

    [Fact]
    public void A_null_list_is_treated_as_none()
    {
        var warnings = new List<string>();

        Build(new ScreenModule(Prefix, [], null), warnings).Screens.Should().BeEmpty();
        warnings.Should().BeEmpty();
    }

    [Fact]
    public void A_valid_screen_of_each_kind_is_kept_with_its_title_trimmed()
    {
        var (screens, warnings) = Run(
            Good("list") with { Title = "  All reports  " },
            new ModuleScreen(ModuleScreenKind.Detail, "one", "One", "view_reports") { Route = "/api/reports/{id}", Fields = [new ModuleScreenField("Title", "string")] },
            WithAction("POST", "/api/reports/settle/{id}"));

        warnings.Should().BeEmpty();
        screens.Select(s => s.Kind).Should().Equal("list", "detail", "form");
        screens[0].Title.Should().Be("All reports");
    }

    [Fact]
    public void A_screen_with_an_unknown_kind_is_dropped_and_the_others_kept()
    {
        var (screens, warnings) = Run(Good("a") with { Kind = "gauge" }, Good("b"));

        screens.Should().ContainSingle().Which.Slug.Should().Be("b");
        warnings.Should().ContainSingle().Which.Should().Contain("Reports").And.Contain("'a'").And.Contain("kind");
    }

    [Theory]
    [InlineData(ModuleScreenKind.List)]
    [InlineData(ModuleScreenKind.Detail)]
    public void A_list_or_detail_without_a_source_is_dropped(string kind)
    {
        var (screens, warnings) = Run(Good("a") with { Kind = kind, ContentType = null }, Good("b"));

        screens.Should().ContainSingle().Which.Slug.Should().Be("b");
        warnings.Should().ContainSingle().Which.Should().Contain("'a'").And.Contain("content type or a route");
    }

    [Theory]
    [InlineData(ModuleScreenKind.List)]
    [InlineData(ModuleScreenKind.Detail)]
    [InlineData(ModuleScreenKind.Form)]
    public void A_screen_without_fields_is_dropped(string kind)
    {
        var (screens, warnings) = Run(Good("a") with { Kind = kind, Fields = [] }, Good("b"));

        screens.Should().ContainSingle().Which.Slug.Should().Be("b");
        warnings.Should().ContainSingle().Which.Should().Contain("'a'").And.Contain("at least one field");
    }

    [Fact]
    public void A_form_with_neither_a_content_type_nor_an_action_is_dropped_and_one_with_either_is_kept()
    {
        var bare = new ModuleScreen(ModuleScreenKind.Form, "bare", "Bare", "view_reports") { Fields = [new ModuleScreenField("Note", "text")] };
        var saving = bare with { Slug = "saving", ContentType = "report" };

        var (screens, warnings) = Run(bare, saving, WithAction("POST", "/api/reports/settle"));

        screens.Select(s => s.Slug).Should().Equal("saving", "settle");
        warnings.Should().ContainSingle().Which.Should().Contain("'bare'").And.Contain("form needs");
    }

    [Theory]
    [InlineData("/api/other/settle")]
    [InlineData("/api/reportsx/settle")]
    [InlineData("/api/reports/../admin")]
    [InlineData("/api/reports?x=1")]
    [InlineData("http://example.com/api/reports/settle")]
    [InlineData("/api/auth/login")]
    [InlineData("")]
    public void An_action_path_outside_the_route_prefix_drops_the_screen(string path)
    {
        var (screens, warnings) = Run(WithAction("POST", path), Good("b"));

        screens.Should().ContainSingle().Which.Slug.Should().Be("b");
        warnings.Should().ContainSingle().Which.Should().Contain("'settle'");
    }

    [Fact]
    public void An_action_path_at_or_under_the_prefix_is_kept()
    {
        Run(WithAction("POST", "/api/reports")).Screens.Should().ContainSingle();
        Run(WithAction("DELETE", "/api/reports/{id}/lines/{line}")).Screens.Should().ContainSingle();
    }

    [Fact]
    public void An_action_path_placeholder_that_is_not_a_field_of_the_screen_drops_the_screen()
    {
        var bad = WithAction("POST", "/api/reports/settle/{id}") with { Slug = "bad", Fields = [new ModuleScreenField("Note", "text")] };

        var (screens, warnings) = Run(bad, Good("ok"));

        screens.Should().ContainSingle().Which.Slug.Should().Be("ok");
        warnings.Should().ContainSingle().Which.Should().Contain("'bad'").And.Contain("{id}").And.Contain("not a field");
    }

    [Fact]
    public void A_placeholder_that_names_a_field_is_kept_and_the_match_is_exact()
    {
        var (kept, keptWarnings) = Run(WithAction("POST", "/api/reports/settle/{id}"));
        var (dropped, _) = Run(WithAction("POST", "/api/reports/settle/{ID}"));

        kept.Should().ContainSingle();
        keptWarnings.Should().BeEmpty();
        dropped.Should().BeEmpty("a placeholder is filled from the field of the same name");
    }

    [Fact]
    public void A_module_with_no_route_prefix_cannot_declare_an_action_or_a_route()
    {
        var warnings = new List<string>();
        var module = new ScreenModule(null, [], WithAction("POST", "/api/reports/settle"), WithRoute("/api/reports/rows"), Good("plain"));

        var entry = Build(module, warnings);

        entry.Screens.Should().ContainSingle().Which.Slug.Should().Be("plain");
        warnings.Should().HaveCount(2);
        warnings.Should().OnlyContain(w => w.Contains("route prefix"));
    }

    [Fact]
    public void A_route_prefix_under_api_auth_is_ignored_with_a_warning()
    {
        var warnings = new List<string>();
        var module = new ScreenModule("/api/auth/x", [], WithAction("POST", "/api/auth/x/y"), Good("plain"));

        var entry = Build(module, warnings);

        entry.Screens.Should().ContainSingle().Which.Slug.Should().Be("plain");
        warnings.Should().Contain(w => w.Contains("route prefix ignored"));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("post")]
    [InlineData("TRACE")]
    [InlineData("")]
    public void An_action_method_outside_the_set_drops_the_screen(string method)
    {
        var (screens, warnings) = Run(WithAction(method, "/api/reports/settle"));

        screens.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("method");
    }

    [Fact]
    public void A_route_outside_the_route_prefix_drops_the_screen()
    {
        var (screens, warnings) = Run(WithRoute("/api/other/rows"), WithRoute("/api/reports/rows") with { Slug = "ok" });

        screens.Should().ContainSingle().Which.Slug.Should().Be("ok");
        warnings.Should().ContainSingle().Which.Should().Contain("route is outside");
    }

    [Fact]
    public void A_screen_naming_both_a_content_type_and_a_route_is_dropped()
    {
        var (screens, warnings) = Run(Good() with { Route = "/api/reports/rows" });

        screens.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("not both");
    }

    [Fact]
    public void A_second_screen_with_the_same_slug_is_dropped_and_the_first_kept()
    {
        var (screens, warnings) = Run(Good() with { Title = "First" }, Good() with { Title = "Second" });

        screens.Should().ContainSingle().Which.Title.Should().Be("First");
        warnings.Should().ContainSingle().Which.Should().Contain("'all'").And.Contain("already used");
    }

    [Fact]
    public void A_field_with_an_unknown_field_type_drops_the_screen()
    {
        var bad = Good("bad") with { Fields = [new ModuleScreenField("Title", "string"), new ModuleScreenField("Size", "gigantic")] };

        var (screens, warnings) = Run(bad, Good("good"));

        screens.Should().ContainSingle().Which.Slug.Should().Be("good");
        warnings.Should().ContainSingle().Which.Should().Contain("'bad'").And.Contain("gigantic");
    }

    [Fact]
    public void Every_field_type_the_registry_knows_is_accepted()
    {
        var types = FieldTypeRegistry.AllowedTypeNames;
        types.Should().NotBeEmpty();
        var screen = Good() with { Fields = types.Select((t, i) => new ModuleScreenField($"F{i}", t)).Take(50).ToArray() };

        Run(screen).Screens.Should().ContainSingle();
    }

    [Theory]
    [InlineData("1bad")]
    [InlineData("has space")]
    [InlineData("")]
    public void A_field_name_outside_the_pattern_drops_the_screen(string name)
    {
        var (screens, warnings) = Run(Good() with { Fields = [new ModuleScreenField(name, "string")] });

        screens.Should().BeEmpty();
        warnings.Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Reports")]
    [InlineData("*")]
    [InlineData("view-reports")]
    public void A_missing_or_malformed_capability_drops_the_screen(string capability)
    {
        var (screens, warnings) = Run(Good() with { Capability = capability });

        screens.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("capability");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bad Slug")]
    [InlineData("-lead")]
    public void A_slug_outside_the_pattern_drops_the_screen(string slug)
    {
        var (screens, warnings) = Run(Good(slug));

        screens.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("slug");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Evil\u202Etitle")]
    [InlineData("Line\nbreak")]
    public void A_title_that_is_empty_or_holds_unsafe_characters_drops_the_screen(string title)
    {
        Run(Good() with { Title = title }).Screens.Should().BeEmpty();
    }

    [Fact]
    public void A_field_label_with_a_format_character_outside_the_basic_plane_drops_that_screen_and_keeps_the_others()
    {
        var tagged = Good("tagged") with
        {
            Fields = [new ModuleScreenField("Title", "string", "Name" + char.ConvertFromUtf32(0xE0041))],
        };

        var (screens, warnings) = Run(tagged, Good("plain"));

        screens.Should().ContainSingle().Which.Slug.Should().Be("plain");
        warnings.Should().ContainSingle().Which.Should().Contain("'tagged'").And.Contain("label of field 'Title'");
    }

    [Fact]
    public void Screens_come_out_ordered_by_position_then_declaration()
    {
        var (screens, _) = Run(Good("c") with { Order = 5 }, Good("a") with { Order = 1 }, Good("b") with { Order = 1 }, Good("d") with { Order = 0 });

        screens.Select(s => s.Slug).Should().Equal("d", "a", "b", "c");
    }

    [Fact]
    public void A_negative_position_drops_the_screen()
    {
        Run(Good() with { Order = -1 }).Screens.Should().BeEmpty();
    }

    [Fact]
    public void Only_the_first_twelve_valid_screens_are_kept()
    {
        var all = Enumerable.Range(1, 14).Select(i => Good($"s{i}")).ToArray();

        var (screens, warnings) = Run(all);

        screens.Should().HaveCount(12);
        warnings.Should().HaveCount(2);
    }

    [Fact]
    public void A_bad_screen_does_not_remove_the_modules_cards_or_other_screens()
    {
        var warnings = new List<string>();
        var module = new ScreenModule(Prefix, [new ConsoleCard("recent", "Recent", "/api/reports/summary")], Good("bad") with { Kind = "nope" }, Good("good"));

        var entry = Build(module, warnings);

        entry.Screens.Should().ContainSingle().Which.Slug.Should().Be("good");
        entry.Cards.Should().ContainSingle();
        entry.Enabled.Should().BeTrue();
    }

    [Fact]
    public void A_disabled_module_gets_no_screens_and_no_warning()
    {
        var warnings = new List<string>();

        var entry = Build(new ScreenModule(Prefix, [], Good("a") with { Kind = "nope" }, Good("b")), warnings, enabled: false);

        entry.Enabled.Should().BeFalse();
        entry.Screens.Should().BeEmpty();
        warnings.Should().BeEmpty();
    }

    [Fact]
    public void A_warning_does_not_carry_control_characters_from_the_screen()
    {
        var (_, warnings) = Run(Good("Bad\u001b[31mslug\nforged line"));

        warnings.Should().ContainSingle();
        warnings[0].Any(char.IsControl).Should().BeFalse();
    }

    [Theory]
    [InlineData("/api/Auth/login")]
    [InlineData("/api/AUTH")]
    [InlineData("/API/auth/login")]
    public void An_action_path_under_auth_in_any_case_drops_the_screen_even_under_a_matching_prefix(string path)
    {
        var warnings = new List<string>();
        var module = new ScreenModule(path, [], WithAction("POST", path), Good("plain"));

        var entry = Build(module, warnings);

        entry.Screens.Should().ContainSingle().Which.Slug.Should().Be("plain");
        warnings.Should().Contain(w => w.Contains("'settle'"));
    }

    [Fact]
    public void A_route_prefix_under_api_auth_in_mixed_case_is_ignored()
    {
        var warnings = new List<string>();
        var module = new ScreenModule("/api/Auth/x", [], WithAction("POST", "/api/Auth/x/login"), Good("plain"));

        var entry = Build(module, warnings);

        entry.Screens.Should().ContainSingle().Which.Slug.Should().Be("plain");
        warnings.Should().Contain(w => w.Contains("route prefix ignored"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/api")]
    public void A_route_prefix_that_is_not_a_path_under_api_is_ignored_and_screens_naming_routes_drop(string prefix)
    {
        var warnings = new List<string>();
        var module = new ScreenModule(prefix, [], WithAction("POST", "/api/reports/settle"), Good("plain"));

        var entry = Build(module, warnings);

        entry.Screens.Should().ContainSingle().Which.Slug.Should().Be("plain");
        warnings.Should().Contain(w => w.Contains("route prefix ignored"));
        warnings.Should().Contain(w => w.Contains("'settle'"));
    }

    [Fact]
    public void A_field_type_is_returned_in_the_registry_spelling()
    {
        var screen = Good() with
        {
            Fields = [new ModuleScreenField("Qty", "Integer"), new ModuleScreenField("Name", "STRING"), new ModuleScreenField("On", "boolean")],
        };

        var (screens, warnings) = Run(screen);

        warnings.Should().BeEmpty();
        screens.Should().ContainSingle().Which.Fields.Select(f => f.Type).Should().Equal("int", "string", "bool");
    }

    [Fact]
    public void Fifty_fields_are_kept_and_fifty_one_drop_the_screen()
    {
        ModuleScreenField[] Fields(int n) => Enumerable.Range(0, n).Select(i => new ModuleScreenField($"F{i}", "string")).ToArray();

        Run(Good() with { Fields = Fields(50) }).Screens.Should().ContainSingle();
        var (screens, warnings) = Run(Good() with { Fields = Fields(51) });

        screens.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("at most 50 fields");
    }

    [Fact]
    public void Ten_actions_are_kept_and_eleven_drop_the_screen()
    {
        ModuleScreen WithActions(int n) => new(ModuleScreenKind.Form, "settle", "Settle", "view_reports")
        {
            Fields = [new ModuleScreenField("Note", "text")],
            Actions = Enumerable.Range(0, n).Select(i => new ModuleScreenAction($"a{i}", "Go", "POST", $"/api/reports/a{i}")).ToArray(),
        };

        Run(WithActions(10)).Screens.Should().ContainSingle();
        var (screens, warnings) = Run(WithActions(11));

        screens.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("at most 10 actions");
    }

    [Fact]
    public void Twelve_screens_are_kept_and_the_thirteenth_is_dropped_with_a_warning()
    {
        var (screens, warnings) = Run(Enumerable.Range(1, 13).Select(i => Good($"s{i}")).ToArray());

        screens.Select(s => s.Slug).Should().Equal(Enumerable.Range(1, 12).Select(i => $"s{i}"));
        warnings.Should().ContainSingle().Which.Should().Contain("'s13'").And.Contain("at most 12 screens");
    }

    [Fact]
    public void The_length_bounds_on_slug_title_and_capability_are_inclusive()
    {
        Run(Good(new string('a', 40))).Screens.Should().ContainSingle();
        Run(Good(new string('a', 41))).Screens.Should().BeEmpty();
        Run(Good() with { Title = new string('t', 60) }).Screens.Should().ContainSingle();
        Run(Good() with { Title = new string('t', 61) }).Screens.Should().BeEmpty();
        Run(Good(capability: new string('c', 60))).Screens.Should().ContainSingle();
        Run(Good(capability: new string('c', 61))).Screens.Should().BeEmpty();
    }

    private sealed class ThrowingModule : IBarakoModule
    {
        public string Name => "Reports";
        public IReadOnlyList<ModuleScreen> ConsoleScreens => throw new InvalidOperationException("boom");
    }

    [Fact]
    public void A_module_whose_screens_throw_still_lists_with_no_screens_and_one_warning()
    {
        var warnings = new List<string>();
        var module = new ThrowingModule();

        var entry = ModuleCatalogue.Of([module], [module], warnings.Add).Entries.Single();

        entry.Screens.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("Reports");
    }
}
