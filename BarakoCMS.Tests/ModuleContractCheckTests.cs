// Aliased: Microsoft.Extensions.DependencyInjection also ships a ServiceCollectionExtensions.
using Host = barakoCMS.Extensions.ServiceCollectionExtensions;
using System.Reflection;
using barakoCMS.Extensions;
using barakoCMS.Modules;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// What the host does with a module that states no contract version but was built against an older
/// one, and what it says to each module when several are refused at once.
/// </summary>
/// <remarks>
/// The assemblies are the checked-in fixtures built by <c>Fixtures/LegacyModules/build.sh</c>, so
/// the references being read are the ones a third-party build really carries.
/// </remarks>
[Collection(nameof(GlobalLoggerCollection))]
public sealed class ModuleContractCheckTests
{
    private const string Guide = "https://github.com/BaryoDev/barakoCMS/blob/master/docs/upgrading-to-6.0.md";

    private static readonly string FixtureDirectory =
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "LegacyModules");

    // A loadable module assembly built against BarakoCMS.Abstractions 5.10.0 that states no
    // ContractVersion and configures Marten in a plain method. It references only the contract
    // package and carries no [BarakoModuleAssembly], so discovery never registers it: a test
    // that wants it registered hands it to DiscoverFrom.
    private static readonly Assembly OldContract =
        Assembly.LoadFrom(Path.Combine(FixtureDirectory, "Barako.Fixture.OldContract.dll"));

    // Built against the 4.2.0 core, before the contract package existed, and skipped whole
    // because it names a type no core has.
    private static readonly Assembly Broken =
        Assembly.LoadFrom(Path.Combine(FixtureDirectory, "Barako.Fixture.Broken.dll"));

    // Built against Abstractions 5.10.0 and skipped whole because one of its actions cannot load.
    private static readonly Assembly OldAction =
        Assembly.LoadFrom(Path.Combine(FixtureDirectory, "Barako.Fixture.OldAction.dll"));

    private class Mod : IBarakoModule
    {
        public string Name { get; init; } = "Test";
        public int Declared { get; init; }
        public int ContractVersion => Declared;
    }

    // One module class cannot be registered twice, so a test that needs several unstated modules
    // at once takes one class each.
    private sealed class ModB : Mod;

    private sealed class ModC : Mod;

    /// <summary>A module with the method contract 1 had and this one removed, as a plain method.</summary>
    private sealed class PlainConfigureMarten : IBarakoModule
    {
        public string Name => "PlainConfigureMarten";

        public void ConfigureMarten(StoreOptions options)
        {
        }
    }

    private static AssemblyName Ref(string name, Version version) => new(name) { Version = version };

    private static IServiceCollection Build(Action<barakoCMS.Modules.BarakoModuleBuilder> modules)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=none",
                ["JWT:Key"] = "test-super-secret-key-that-is-at-least-32-chars-long",
            })
            .Build();

        Host.AddBarakoCMS(services.AsDevelopmentHost(), config, m =>
        {
            m.Discover = false;
            modules(m);
        });
        return services;
    }

    /// <summary>
    /// The blocker case: an old module says nothing about its contract, loads, and would never have
    /// its Marten method called. The assembly it ships in is what gives it away.
    /// </summary>
    [Fact]
    public void A_module_built_against_older_abstractions_that_states_no_version_is_refused_by_name()
    {
        var act = () => Build(m => m.DiscoverFrom(OldContract));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*OldContractFixture*", "the operator has to be told which module")
            .WithMessage("*BarakoCMS.Abstractions 5.10.0*", "and what it was built against")
            .WithMessage("*must be rebuilt*", "and what to do about it")
            .WithMessage($"*{Guide}*", "with a link that works outside a checkout");
    }

    [Fact]
    public void The_refusal_for_a_stated_old_version_and_an_unstated_one_ends_the_same_way()
    {
        var stated = ModuleContractCheck.Refusal([new Mod { Name = "Stated", Declared = 1 }])!;
        var unstated = ModuleContractCheck.Refusal([new Mod { Name = "Unstated" }], _ =>
            [Ref("BarakoCMS.Abstractions", new Version(5, 10, 0, 0))])!;

        stated.Should().Contain("Stated must be rebuilt").And.Contain(Guide);
        unstated.Should().Contain("Unstated must be rebuilt").And.Contain(Guide);
        unstated[unstated.IndexOf("must be rebuilt", StringComparison.Ordinal)..]
            .Should().Be(stated[stated.IndexOf("must be rebuilt", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void A_module_built_against_the_current_abstractions_is_not_refused()
    {
        ModuleContractCheck.Refusal([new Mod { Name = "Current" }], _ =>
            [Ref("BarakoCMS.Abstractions", ModuleContractCheck.MinimumAbstractions)])
            .Should().BeNull("this is the control that keeps the check from refusing everything");
    }

    [Fact]
    public void A_module_built_before_the_contract_package_is_refused_only_for_a_member_it_overrides_that_was_removed()
    {
        var oldCore = new[] { Ref("barakoCMS", new Version(4, 2, 0, 0)) };

        ModuleContractCheck.OlderContractReason(typeof(PlainConfigureMarten), oldCore)
            .Should().Contain("ConfigureMarten");
        ModuleContractCheck.OlderContractReason(typeof(Mod), oldCore)
            .Should().BeNull("a 4.x module that overrides nothing removed still loads, as the 4.2 fixture does");
        ModuleContractCheck.OlderContractReason(
                typeof(PlainConfigureMarten), [Ref("BarakoCMS.Abstractions", ModuleContractCheck.MinimumAbstractions)])
            .Should().BeNull("a module built for this contract is judged by its reference, not by a method name");
    }

    /// <summary>
    /// One old module and one from the future in the same list. Telling the future one to rebuild
    /// against an older contract would send its author the wrong way.
    /// </summary>
    [Fact]
    public void Advice_is_given_per_module_when_one_is_too_old_and_one_is_from_the_future()
    {
        var message = ModuleContractCheck.Refusal(
        [
            new Mod { Name = "OldOne", Declared = 1 },
            new Mod { Name = "FutureOne", Declared = ModuleContract.Version + 1 },
        ])!;

        message.Should().Contain("OldOne must be rebuilt");
        message.Should().NotContain("FutureOne must be rebuilt");
        message.Should().Contain("FutureOne asks for a newer contract");
        message.Should().NotContain("OldOne asks for a newer contract");
        message.Should().Contain("OldOne (declares contract v1)").And.Contain($"FutureOne (declares contract v{ModuleContract.Version + 1})");
    }

    [Fact]
    public void Modules_that_state_no_version_are_listed_in_one_line_at_start()
    {
        var sink = new LegacyModuleHostTests.CollectingSink();
        using (sink.Installed())
        {
            Build(m =>
            {
                m.Add(new Mod { Name = "Silent2" });
                m.Add(new ModB { Name = "Stated", Declared = ModuleContract.Version });
                m.Add(new ModC { Name = "Silent1" });
            });
        }

        var lines = sink.Events
            .Where(e => e.Level == LogEventLevel.Information && e.RenderMessage().Contains("state no ContractVersion"))
            .Select(e => e.RenderMessage())
            .ToList();

        lines.Should().ContainSingle("one line, not one per module");
        lines[0].Should().Contain("Silent1, Silent2").And.NotContain("Stated");
    }

    [Fact]
    public void No_line_is_logged_when_every_module_states_its_version()
    {
        var sink = new LegacyModuleHostTests.CollectingSink();
        using (sink.Installed())
        {
            Build(m => m.Add(new Mod { Name = "Stated", Declared = ModuleContract.Version }));
        }

        sink.Events.Should().NotContain(e => e.RenderMessage().Contains("state no ContractVersion"));
    }

    /// <summary>
    /// An assembly with a type that cannot load never reaches the contract check, because discovery
    /// skips it whole. The warning has to carry the same advice.
    /// </summary>
    [Fact]
    public void A_skipped_assembly_built_against_older_abstractions_is_told_to_rebuild()
    {
        var sink = new LegacyModuleHostTests.CollectingSink();
        using (sink.Installed())
        {
            Build(m => m.DiscoverFrom(OldAction));
        }

        var warning = sink.Events
            .Where(e => e.Level == LogEventLevel.Warning)
            .Select(e => e.RenderMessage())
            // Serilog renders the name in quotes. The closing quote keeps out Barako.Fixture.OldActionBoth,
            // which another test loads into this process and the endpoint scan warns about too.
            .Single(m => m.StartsWith("Skipping \"Barako.Fixture.OldAction\" ", StringComparison.Ordinal));

        warning.Should().Contain("BarakoCMS.Abstractions 5.10.0");
        warning.Should().Contain("older module contract");
        warning.Should().Contain("has to be rebuilt");
        warning.Should().Contain(Guide);
    }

    [Fact]
    public void A_skipped_assembly_built_against_a_pre_split_core_is_told_to_rebuild()
    {
        var sink = new LegacyModuleHostTests.CollectingSink();
        using (sink.Installed())
        {
            Build(m => m.DiscoverFrom(Broken));
        }

        sink.Events.Where(e => e.Level == LogEventLevel.Warning)
            .Select(e => e.RenderMessage())
            .Single(m => m.StartsWith("Skipping \"Barako.Fixture.Broken\" ", StringComparison.Ordinal))
            .Should().Contain("barakoCMS 4.2.0").And.Contain("has to be rebuilt").And.Contain(Guide);
    }

    [Fact]
    public void A_skipped_assembly_built_for_this_contract_gets_no_rebuild_advice()
    {
        ModuleContractCheck.SkippedAdvice([Ref("BarakoCMS.Abstractions", ModuleContractCheck.MinimumAbstractions)])
            .Should().BeEmpty("the type that cannot load is a defect in the build, not an old contract");
    }

    [Fact]
    public void An_unmarked_library_built_against_older_abstractions_is_told_it_needs_a_rebuild_too()
    {
        var sink = new LegacyModuleHostTests.CollectingSink();
        using (sink.Installed())
        {
            Host.WarnUnmarked([OldContract]);
        }

        var message = sink.Events.Should().ContainSingle().Which.RenderMessage();
        message.Should().Contain("BarakoModuleAssembly").And.Contain("has to be rebuilt").And.Contain(Guide);
    }
}
