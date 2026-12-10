using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using BarakoCMS.FeatureFlags;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// Feature Flags is the first module to declare console screens. The catalogue must keep every one
/// of them with no warning, since a dropped screen is silent to everyone but whoever reads the log.
/// </summary>
public class FeatureFlagsScreensTests
{
    private static (ModuleCatalogueEntry Entry, List<string> Warnings) Build()
    {
        var warnings = new List<string>();
        var module = new FeatureFlagsModule();
        var entry = ModuleCatalogue.Of([module], [module], warnings.Add, FieldTypeRegistry.CanonicalName).Entries.Single();
        return (entry, warnings);
    }

    [Fact]
    public void Every_declared_screen_survives_the_catalogue_with_no_warning()
    {
        var (entry, warnings) = Build();

        warnings.Should().BeEmpty();
        entry.Screens.Select(s => s.Slug).Should().Equal(new FeatureFlagsModule().ConsoleScreens.Select(s => s.Slug));
        entry.Screens.Select(s => (s.Kind, s.Slug)).Should().Equal(
            (ModuleScreenKind.List, "flags"), (ModuleScreenKind.Form, "flag"));
    }

    [Fact]
    public void Every_screen_asks_for_the_capability_the_admin_routes_require()
    {
        var (entry, _) = Build();

        entry.Screens.Should().OnlyContain(s => s.Capability == FeatureFlagCapabilities.ManageFeatureFlags);
    }

    [Fact]
    public void The_list_reads_the_admin_route_and_the_form_saves_to_it()
    {
        var (entry, _) = Build();

        var list = entry.Screens.Single(s => s.Slug == "flags");
        var form = entry.Screens.Single(s => s.Slug == "flag");

        list.Route.Should().Be("/api/feature-flags/admin");
        list.Actions.Select(a => (a.Method, a.Path)).Should().Equal(
            ("POST", "/api/feature-flags/admin/{key}/toggle"), ("DELETE", "/api/feature-flags/admin/{key}"));
        form.Actions.Should().ContainSingle().Which.Should().Match<ModuleScreenAction>(
            a => a.Method == "POST" && a.Path == "/api/feature-flags/admin");
    }

    [Fact]
    public void Every_screen_is_deployment_wide_and_every_path_placeholder_is_a_field_of_its_screen()
    {
        var (entry, warnings) = Build();

        warnings.Should().BeEmpty("the placeholder rule dropped nothing");
        entry.Screens.Should().OnlyContain(s => s.DeploymentWide);
        entry.Screens.Single(s => s.Slug == "flags").Actions.Should().OnlyContain(a => a.Path.Contains("{key}"));
        entry.Screens.Single(s => s.Slug == "flags").Fields.Select(f => f.Name).Should().Contain("key");
    }

    [Fact]
    public void The_list_declares_the_targeting_columns_the_form_needs()
    {
        var (entry, _) = Build();

        var list = entry.Screens.Single(s => s.Slug == "flags");
        list.Fields.Select(f => f.Name).Should().Contain(["tenantSlugs", "userEmails"]);
        list.Fields.Single(f => f.Name == "tenantSlugs").Type.Should().Be("array");
    }

    [Fact]
    public void The_edit_link_fills_every_field_of_the_flag_form_from_the_list()
    {
        var (entry, warnings) = Build();

        warnings.Should().BeEmpty();
        var list = entry.Screens.Single(s => s.Slug == "flags");
        var form = entry.Screens.Single(s => s.Slug == "flag");
        var link = list.Links.Should().ContainSingle().Which;
        link.Name.Should().Be("edit");
        link.Screen.Should().Be("flag");
        link.Values.Select(v => v.Target).Should().BeEquivalentTo(form.Fields.Select(f => f.Name));
        link.Values.Should().HaveCount(7);
        link.Values.Should().OnlyContain(v => v.Target == v.Field, "the list and the form name each field alike");
        link.Values.Select(v => v.Field).Should().OnlyContain(f => list.Fields.Any(x => x.Name == f));
    }

    [Fact]
    public void The_form_has_no_links_and_the_list_links_only_to_the_form()
    {
        var (entry, _) = Build();

        entry.Screens.Single(s => s.Slug == "flag").Links.Should().BeEmpty();
        entry.Screens.Single(s => s.Slug == "flags").Links.Should().ContainSingle().Which.Screen.Should().Be("flag");
    }

    [Fact]
    public void The_visibility_field_offers_the_flag_levels_with_labels_on_both_screens()
    {
        var (entry, _) = Build();

        entry.Screens.Should().HaveCount(2);
        foreach (var screen in entry.Screens)
        {
            var options = screen.Fields.Single(f => f.Name == "visibility").Options;
            options.Select(o => o.Value).Should().Equal(Enum.GetNames<FlagVisibility>());
            options.Select(o => o.Label).Should().Equal("Anyone", "Signed-in callers", "Flag managers");
        }
    }
}
