using Xunit;
using FluentAssertions;
using barakoCMS.Modules;
using barakoCMS.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests;

/// <summary>
/// The contract version exists so a module author finds out they are on the wrong side of a change,
/// rather than discovering it as a failure somewhere that does not mention their module.
/// </summary>
public class ModuleContractTests
{
    private sealed class Mod : IBarakoModule
    {
        public string Name { get; init; } = "Test";
        public int Declared { get; init; }
        public int ContractVersion => Declared;
    }

    /// <summary>
    /// The registration that <c>GET /api/modules</c> and the seed runner both read.
    /// </summary>
    /// <remarks>
    /// One line in AddBarakoCMS, and until this test nothing in the tree observed it. Deleting it
    /// leaves the whole suite green while every deployment reports running no modules at all and no
    /// module ever seeds, because the endpoint tests supply their own singletons and the empty-list
    /// test asserts the empty answer it would then always give.
    /// </remarks>
    [Fact]
    public void A_registered_module_is_resolvable_as_IBarakoModule()
    {
        var module = new Mod { Name = "Resolvable", Declared = 0 };

        Build(module).Should().ContainSingle(d =>
            d.ServiceType == typeof(IBarakoModule) && ReferenceEquals(d.ImplementationInstance, module),
            "GET /api/modules and the module seed runner both read this registration");
    }

    private static IServiceCollection Build(params IBarakoModule[] modules)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "ConnectionStrings:DefaultConnection", "Host=localhost;Database=none" },
                { "JWT:Key", "test-super-secret-key-that-is-at-least-32-chars-long" },
            })
            .Build();

        services.AsDevelopmentHost().AddBarakoCMS(config, m =>
        {
            // The explicit list is the subject. Discovery would add every module this test
            // project references, and this file is about what the host was handed.
            m.Discover = false;
            foreach (var mod in modules) m.Add(mod);
        });
        return services;
    }

    // The control. Without it, a check that refuses everything passes every test below.
    [Fact]
    public void A_module_declaring_the_current_contract_loads()
    {
        var act = () => Build(new Mod { Name = "Current", Declared = ModuleContract.Version });

        act.Should().NotThrow("a module written for this exact contract is the case that must work");
    }

    // Unstated is accepted on purpose: every module written before 3.21 declares nothing, and
    // refusing them would break the ecosystem to enforce a field they could not have known about.
    [Fact]
    public void A_module_that_states_nothing_still_loads()
    {
        var act = () => Build(new Mod { Name = "Silent", Declared = 0 });

        act.Should().NotThrow("unstated must stay loadable, or every existing module breaks");
    }

    [Fact]
    public void A_module_from_the_future_is_refused_by_name()
    {
        var act = () => Build(new Mod { Name = "TooNew", Declared = ModuleContract.Version + 1 });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*TooNew*", "the message has to name the module, or the operator cannot act on it")
            .WithMessage($"*v{ModuleContract.Version + 1}*", "and the version it asked for")
            .WithMessage($"*v{ModuleContract.MinimumSupported} through v{ModuleContract.Version}*",
                "and the range core actually accepts. The first version of this message said "
              + "\"and up\", which the check does not do: anything above Version is rejected. That "
              + "was harmless only while the two constants were equal, so it is pinned here rather "
              + "than left to be discovered when they diverge");
    }

    /// <summary>
    /// A module built against contract 1 overrides members this core no longer has. Its
    /// <c>ContractVersion</c> was inlined at compile time, so it still says 1, and that is what lets
    /// the host refuse it at start instead of letting it fail at its first call to a removed member.
    /// </summary>
    [Fact]
    public void A_module_built_against_the_first_contract_is_refused_at_start_and_told_what_to_do()
    {
        var act = () => Build(new Mod { Name = "BuiltAgainstOne", Declared = 1 });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*BuiltAgainstOne*", "the message has to name the module")
            .WithMessage("*declares contract v1*", "and the version it declared")
            .WithMessage("*ConfigureMarten*", "and say which members went, so the author knows it is not a mistake")
            .WithMessage("*https://github.com/BaryoDev/barakoCMS/blob/master/docs/upgrading-to-6.0.md*", "and where the replacements are, as a link that works outside a checkout")
            .WithMessage("*BarakoCMS.Abstractions*", "and what to rebuild against");
    }

    [Fact]
    public void A_module_from_the_future_is_not_told_to_rebuild_against_an_older_contract()
    {
        var act = () => Build(new Mod { Name = "TooNewToo", Declared = ModuleContract.Version + 1 });

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().NotContain("ConfigureMarten", "the removal advice is for a module that is too old");
    }

    [Fact]
    public void The_contract_version_is_not_the_cms_version()
    {
        // Guards the decision rather than the value: coupling them would mean either a major release
        // whenever a hook gained a parameter, or a silent contract change inside a patch.
        ModuleContract.Version.Should().BeGreaterThan(0);
        ModuleContract.MinimumSupported.Should().BeLessThanOrEqualTo(ModuleContract.Version);
    }
}
