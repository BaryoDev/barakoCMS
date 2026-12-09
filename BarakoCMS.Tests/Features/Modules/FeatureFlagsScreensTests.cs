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
    public void Every_field_is_a_property_of_the_flag_the_admin_routes_use()
    {
        var (entry, _) = Build();
        var read = typeof(FlagDto).GetProperties().Select(p => p.Name).ToHashSet();
        var written = typeof(UpsertFlagRequest).GetProperties().Select(p => p.Name).ToHashSet();

        entry.Screens.Single(s => s.Slug == "flags").Fields.Select(f => f.Name).Should().OnlyContain(n => read.Contains(n));
        entry.Screens.Single(s => s.Slug == "flag").Fields.Select(f => f.Name).Should().OnlyContain(n => written.Contains(n));
    }
}
