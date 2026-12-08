// Aliased: Microsoft.Extensions.DependencyInjection also ships a ServiceCollectionExtensions.
using Host = barakoCMS.Extensions.ServiceCollectionExtensions;
using System.Reflection;
using barakoCMS.Extensions;
using barakoCMS.Modules;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// What a module assembly that cannot load does to a host, and what a library that is not a module
/// does (#1010). <c>Barako.Fixture.Broken</c> defines a module beside a type no barakoCMS has;
/// <c>Barako.Fixture.Library</c> has the same broken type and no module. Both are built by
/// <c>Fixtures/LegacyModules/build.sh</c>.
/// </summary>
public class ModuleLoadFailureTests
{
    private static readonly string FixtureDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "LegacyModules");

    // Loading it is safe for every other host in this process: it defines a module, so the
    // endpoint scan skips it.
    private static readonly Assembly Broken = Assembly.LoadFrom(Path.Combine(FixtureDirectory, "Barako.Fixture.Broken.dll"));

    // Built against BarakoCMS.Abstractions 5.10.0, where IWorkflowAction still has ExecuteAsync and
    // a default RunAsync. Its module loads, and its action, which implements only ExecuteAsync, does
    // not. The same applies to any process that loads it: it defines a module, so the endpoint scan
    // skips it.
    private static readonly Assembly OldAction = Assembly.LoadFrom(Path.Combine(FixtureDirectory, "Barako.Fixture.OldAction.dll"));

    private static IConfiguration Config(params (string Key, string Value)[] settings)
    {
        var pairs = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=none",
            ["JWT:Key"] = IntegrationTestFixture.JwtKey,
        };
        foreach (var (key, value) in settings) pairs[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(pairs).Build();
    }

    [Fact]
    public void Enabling_a_module_whose_assembly_cannot_load_names_the_assembly_and_the_missing_type()
    {
        var sink = new LegacyModuleHostTests.CollectingSink();
        var services = new ServiceCollection();

        Action act;
        using (sink.Installed())
        {
            act = () => services.AsDevelopmentHost().AddBarakoCMS(
                Config(("BarakoCMS:Modules:Enabled", "BrokenFixture")),
                modules =>
                {
                    modules.Discover = false;
                    modules.DiscoverFrom(Broken);
                });

            act.Should().Throw<InvalidOperationException>()
                .WithMessage("*'BrokenFixture'*")
                .WithMessage("*Barako.Fixture.Broken*barakoCMS.Models.NeverShipped*");
        }

        sink.Events.Where(e => e.Level == LogEventLevel.Warning)
            .Select(e => e.RenderMessage())
            .Should().Contain(m => m.Contains("Barako.Fixture.Broken") && m.Contains("barakoCMS.Models.NeverShipped"),
                "discovery warns when it skips the assembly, before anything can throw");
    }

    /// <summary>
    /// A module built for 5.x whose workflow action implements only <c>ExecuteAsync</c> has nothing
    /// to run once that member is gone, and the host says so at load rather than when a workflow
    /// reaches the action.
    /// </summary>
    [Fact]
    public void Enabling_a_module_whose_workflow_action_implements_only_ExecuteAsync_names_the_assembly_and_the_action()
    {
        var sink = new LegacyModuleHostTests.CollectingSink();
        var services = new ServiceCollection();

        Action act;
        using (sink.Installed())
        {
            act = () => services.AsDevelopmentHost().AddBarakoCMS(
                Config(("BarakoCMS:Modules:Enabled", "OldActionFixture")),
                modules =>
                {
                    modules.Discover = false;
                    modules.DiscoverFrom(OldAction);
                });

            act.Should().Throw<InvalidOperationException>()
                .WithMessage("*'OldActionFixture'*")
                .WithMessage("*Barako.Fixture.OldAction*Barako.Fixture.OldAction.OldShapeAction*RunAsync*")
                .WithMessage("*Barako.Fixture.OldAction.ContextOnlyAction*RunAsync*");
        }

        sink.Events.Where(e => e.Level == LogEventLevel.Warning)
            .Select(e => e.RenderMessage())
            .Should().Contain(m => m.Contains("Barako.Fixture.OldAction.OldShapeAction") && m.Contains("RunAsync"),
                "discovery warns with the action type that cannot load and the member it lacks");
    }

    [Fact]
    public void Adding_a_module_whose_workflow_action_implements_only_ExecuteAsync_is_refused()
    {
        var module = (IBarakoModule)Activator.CreateInstance(
            OldAction.GetType("Barako.Fixture.OldAction.OldActionFixtureModule", throwOnError: true)!)!;

        var act = () => new BarakoModuleBuilder().Add(module);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Barako.Fixture.OldAction*cannot load*Barako.Fixture.OldAction.OldShapeAction*RunAsync*");
    }

    /// <summary>
    /// Both shapes that keep <c>ExecuteAsync</c> and add the new <c>RunAsync</c>. A public method
    /// of that name is only an extra method on the class, so it loads. An explicit implementation
    /// names an interface member that no longer exists, which the runtime refuses, with the member
    /// in the message.
    /// </summary>
    [Fact]
    public void An_action_that_also_implements_RunAsync_loads_unless_it_implements_ExecuteAsync_explicitly()
    {
        var both = Assembly.LoadFrom(Path.Combine(FixtureDirectory, "Barako.Fixture.OldActionBoth.dll"));

        BarakoModuleBuilder.TryLoadTypes(both, out var loaded, out var missing).Should().BeFalse();

        loaded.Select(t => t.Name).Should().Contain("PublicBothAction").And.NotContain("ExplicitBothAction");
        missing.Should().ContainSingle().Which.Should().Contain("ExecuteAsync");

        var module = (IBarakoModule)Activator.CreateInstance(
            both.GetType("Barako.Fixture.OldActionBoth.OldActionBothModule", throwOnError: true)!)!;
        var act = () => new BarakoModuleBuilder().Add(module);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Barako.Fixture.OldActionBoth*ExecuteAsync*");
    }

    /// <summary>
    /// An action type in a shared library, not the module's own assembly, does not fail the
    /// module assembly's load. It fails when the module names it, and the host refuses the module
    /// there with the same naming as the other load refusals.
    /// </summary>
    [Fact]
    public void A_module_that_adds_an_action_type_from_another_assembly_that_cannot_load_is_refused()
    {
        var services = new ServiceCollection();

        var act = () => services.AsDevelopmentHost().AddBarakoCMS(Config(), modules =>
        {
            modules.Discover = false;
            modules.Add(new SharedLibraryActionModule(OldAction));
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'SharedLibraryFixture'*Barako.Fixture.OldAction.OldShapeAction*cannot load*RunAsync*");
    }

    /// <summary>A module that names an action defined elsewhere, found by reflection so this assembly compiles without it.</summary>
    private sealed class SharedLibraryActionModule(Assembly library) : IBarakoModule
    {
        public string Name => "SharedLibraryFixture";

        public void ConfigureWorkflowActions(IModuleWorkflowActions actions)
        {
            var action = library.GetType("Barako.Fixture.OldAction.OldShapeAction", throwOnError: true)!;
            typeof(IModuleWorkflowActions).GetMethod(nameof(IModuleWorkflowActions.Add))!
                .MakeGenericMethod(action)
                .Invoke(actions, ["SharedLibraryFixture.Old"]);
        }
    }

    [Fact]
    public void An_assembly_discovery_skips_is_warned_about_once()
    {
        var sink = new LegacyModuleHostTests.CollectingSink();
        var services = new ServiceCollection();

        using (sink.Installed())
        {
            services.AsDevelopmentHost().AddBarakoCMS(Config(), modules =>
            {
                modules.Discover = false;
                modules.DiscoverFrom(Broken);
            });
        }

        sink.Events.Where(e => e.Level == LogEventLevel.Warning)
            .Select(e => e.RenderMessage())
            .Where(m => m.Contains("Barako.Fixture.Broken"))
            .Should().ContainSingle("discovery warns, and the endpoint scan leaves out what discovery skipped without warning again");
    }

    [Fact]
    public void Adding_a_module_whose_assembly_cannot_load_is_refused()
    {
        var module = (IBarakoModule)Activator.CreateInstance(
            Broken.GetType("Barako.Fixture.Broken.BrokenFixtureModule", throwOnError: true)!)!;

        var act = () => new BarakoModuleBuilder().Add(module);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Barako.Fixture.Broken*barakoCMS.Models.NeverShipped*",
                "the endpoint scan leaves the assembly out, so the module would run with none of its endpoints");
    }

    /// <summary>
    /// The library is never loaded into this process (the build copies it under another extension so
    /// nothing loads it by accident): every later host would scan it and fail, which is the point.
    /// A stand-in that fails <c>GetTypes</c> the way it would, with the
    /// library's file as its location, is enough for the decision.
    /// </summary>
    [Fact]
    public void A_library_that_defines_no_module_is_still_scanned_so_its_load_failure_surfaces()
    {
        var library = new UnloadableAssembly(Path.Combine(FixtureDirectory, "Barako.Fixture.Library.metadata"), "Barako.Fixture.Library");

        Host.LoadsOrIsSkipped(library).Should().BeTrue(
            "a host's own library is not a module to leave out; FastEndpoints scans it and fails as before");
    }

    [Fact]
    public void A_module_assembly_whose_module_type_itself_cannot_load_is_still_recognised_and_skipped()
    {
        // The control for the test above: the same stand-in over a file that defines a module.
        var module = new UnloadableAssembly(Path.Combine(FixtureDirectory, "Barako.Fixture.Broken.dll"), "Barako.Fixture.Broken.Standin");

        Host.LoadsOrIsSkipped(module).Should().BeFalse();
    }

    private sealed class UnloadableAssembly(string location, string name) : Assembly
    {
        public override string Location => location;

        public override string FullName => GetName().FullName;

        public override bool IsDynamic => false;

        public override AssemblyName GetName() => new(name) { Version = new Version(1, 0, 0, 0) };

        public override AssemblyName GetName(bool copiedName) => GetName();

        public override AssemblyName[] GetReferencedAssemblies() => [new AssemblyName("barakoCMS")];

        // Nothing loads, the way a module whose own module type is missing fails.
        public override Type[] GetTypes() => throw new ReflectionTypeLoadException(
            [null], [new TypeLoadException("Could not load type 'barakoCMS.Models.NeverShipped' from assembly 'barakoCMS'.")]);
    }
}
