using System.Text.RegularExpressions;
using barakoCMS.Core.Validation;
using barakoCMS.Modules;
using FluentAssertions;
using MyBarakoModule;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// The module template starts a new module with a list screen and a form screen. They must pass the
/// catalogue with no warning, ask for capabilities the template's own endpoints require, and name
/// routes the template's endpoints serve, so a generated module's console does not start with a
/// screen that is dropped or that leads to a 404.
/// </summary>
public partial class ModuleTemplateScreensTests
{
    private static (ModuleCatalogueEntry Entry, List<string> Warnings) Build()
    {
        var warnings = new List<string>();
        var module = new ModuleNameModule();
        var entry = ModuleCatalogue.Of([module], [module], warnings.Add, FieldTypeRegistry.CanonicalName).Entries.Single();
        return (entry, warnings);
    }

    [GeneratedRegex("""\b(Get|Post|Put|Patch|Delete)\("([^"]+)"\)""")]
    private static partial Regex RouteCall();

    // What the template's endpoints declare in Configure(), as (METHOD, path).
    private static List<(string Method, string Path)> TemplateRoutes() =>
        Directory.GetFiles(
                Path.Combine(RepoPaths.Root, "BarakoCMS.Templates", "templates", "barakocms-module", "src", "MyBarakoModule", "Features"),
                "Endpoint.cs", SearchOption.AllDirectories)
            .SelectMany(f => RouteCall().Matches(File.ReadAllText(f)))
            .Select(m => (m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value))
            .ToList();

    [Fact]
    public void The_template_module_keeps_a_list_and_a_form_screen_with_no_warning()
    {
        var (entry, warnings) = Build();

        warnings.Should().BeEmpty();
        entry.Screens.Select(s => (s.Kind, s.Slug)).Should().Equal(
            (ModuleScreenKind.List, "notes"), (ModuleScreenKind.Form, "note"));
    }

    [Fact]
    public void The_module_names_its_own_route_prefix()
    {
        new ModuleNameModule().ConsoleRoutePrefix.Should().Be("/api/modulename");
        TemplateRoutes().Should().OnlyContain(r => r.Path.StartsWith("/api/modulename/", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_screen_asks_for_a_capability_the_module_declares()
    {
        var (entry, _) = Build();

        entry.Screens.Select(s => s.Capability).Should().OnlyContain(c => ModuleNameCapabilities.All.Contains(c));
        entry.Screens.Single(s => s.Kind == ModuleScreenKind.List).Capability.Should().Be(ModuleNameCapabilities.ReadNotes);
        entry.Screens.Single(s => s.Kind == ModuleScreenKind.Form).Capability.Should().Be(ModuleNameCapabilities.WriteNotes);
    }

    [Fact]
    public void The_list_route_and_the_save_action_are_routes_the_template_serves()
    {
        var (entry, _) = Build();
        var routes = TemplateRoutes();
        routes.Should().NotBeEmpty("the scan found no endpoint, so every check below would pass for nothing");

        var list = entry.Screens.Single(s => s.Kind == ModuleScreenKind.List);
        var form = entry.Screens.Single(s => s.Kind == ModuleScreenKind.Form);
        var save = form.Actions.Should().ContainSingle().Subject;

        routes.Should().Contain(("GET", list.Route!));
        routes.Should().Contain((save.Method, save.Path));
    }

    [Fact]
    public void Field_names_are_camelCase_json_names()
    {
        var (entry, _) = Build();

        entry.Screens.SelectMany(s => s.Fields).Select(f => f.Name)
            .Should().OnlyContain(n => char.IsLower(n[0]));
        entry.Screens.Single(s => s.Kind == ModuleScreenKind.List).Fields.Select(f => f.Name)
            .Should().Equal("title", "createdAt");
    }
}
