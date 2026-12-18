// Aliased: Microsoft.Extensions.DependencyInjection also ships a ServiceCollectionExtensions.
using Host = barakoCMS.Extensions.ServiceCollectionExtensions;
using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Modules;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The keys a module may give a kind of data step, and what the host does with a module that breaks them: a refusal at
/// startup that names the module and the key, for a key core owns, one outside the module's prefix and one added before (#1204).
/// </summary>
[Collection(nameof(GlobalLoggerCollection))]
public sealed class ModuleDataStepKindRegistrationTests
{
    private sealed class Mod(string name) : IBarakoModule
    {
        public string Name { get; } = name;
    }

    private sealed class Quiet : IDataStepKind
    {
        public IReadOnlyList<string> Validate(IReadOnlyList<string> fields, JsonElement with) => [];

        public IReadOnlyDictionary<string, object>? Rewrite(IReadOnlyDictionary<string, object> entry, IReadOnlyList<string> fields, JsonElement with) => null;
    }

    private static IModuleDataSteps For(ModuleDataStepRegistry registry, string module) => registry.For(new Mod(module));

    [Fact]
    public void A_prefixed_key_registers_and_is_found_by_its_key_and_by_no_other()
    {
        var registry = new ModuleDataStepRegistry();
        var kind = new Quiet();

        For(registry, "Shop").AddKind("Shop.tidy", kind);

        registry.Kinds.Find("Shop.tidy").Should().BeSameAs(kind);
        registry.Kinds.Find("Shop.other").Should().BeNull();
        registry.Kinds.Find("renameField").Should().BeNull();
        registry.Kinds.Keys.Should().Equal("Shop.tidy");
    }

    [Theory]
    [InlineData("tidy")]
    [InlineData("Other.tidy")]
    [InlineData("Shop.")]
    [InlineData("")]
    [InlineData("shop.tidy")]
    public void A_key_outside_the_module_prefix_is_refused(string key)
    {
        var act = () => For(new ModuleDataStepRegistry(), "Shop").AddKind(key, new Quiet());

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("starts with 'Shop.'");
    }

    [Fact]
    public void A_key_of_129_characters_is_refused_and_128_is_the_limit()
    {
        var tooLong = () => For(new ModuleDataStepRegistry(), "Shop").AddKind("Shop." + new string('x', 124), new Quiet());
        var limit = () => For(new ModuleDataStepRegistry(), "Shop").AddKind("Shop." + new string('x', 123), new Quiet());

        tooLong.Should().Throw<InvalidOperationException>();
        limit.Should().NotThrow("128 characters is the limit itself");
    }

    [Fact]
    public void A_key_that_holds_a_control_character_is_refused()
    {
        var control = () => For(new ModuleDataStepRegistry(), "Shop").AddKind("Shop.ti\ndy", new Quiet());

        control.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("renameField")]
    [InlineData("setDefault")]
    [InlineData("splitField")]
    [InlineData("convert")]
    public void A_key_core_has_cannot_be_taken(string core)
    {
        // A module named after the key would pass the prefix test if it had a dot, so the clash check has to say it first.
        var act = () => For(new ModuleDataStepRegistry(), core).AddKind(core, new Quiet());

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain($"'{core}', which core already owns");
    }

    [Fact]
    public void A_key_that_was_added_before_is_refused_and_the_message_names_the_module_and_the_key()
    {
        var registry = new ModuleDataStepRegistry();
        For(registry, "Shop").AddKind("Shop.tidy", new Quiet());

        var again = () => For(registry, "Shop").AddKind("Shop.tidy", new Quiet());

        again.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Shop'").And.Contain("'Shop.tidy'").And.Contain("already added");
        registry.Kinds.Keys.Should().Equal("Shop.tidy");
    }

    [Fact]
    public void A_kind_that_is_null_is_refused()
    {
        var act = () => For(new ModuleDataStepRegistry(), "Shop").AddKind("Shop.tidy", null!);

        act.Should().Throw<ArgumentNullException>();
    }

    private sealed class Adds(string name, Action<IModuleDataSteps> add) : IBarakoModule
    {
        public string Name { get; } = name;

        public void ConfigureDataSteps(IModuleDataSteps steps) => add(steps);
    }

    // The builder takes one module of a class once, so a test that needs a second module needs a second class.
    private sealed class AddsOther(string name, Action<IModuleDataSteps> add) : IBarakoModule
    {
        public string Name { get; } = name;

        public void ConfigureDataSteps(IModuleDataSteps steps) => add(steps);
    }

    private static IServiceCollection Build(params IBarakoModule[] modules)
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
            foreach (var module in modules)
            {
                m.Add(module);
            }
        });
        return services;
    }

    [Fact]
    public void The_host_gives_the_kinds_a_module_adds_to_the_one_set_the_package_plan_and_install_read()
    {
        var kind = new Quiet();
        var services = Build(new Adds("Shop", s => s.AddKind("Shop.tidy", kind)), new AddsOther("Other", s => s.AddKind("Other.tidy", new Quiet())));

        var kinds = services.Where(d => d.ServiceType == typeof(ModuleDataStepKinds)).Should().ContainSingle().Subject.ImplementationInstance
            .Should().BeOfType<ModuleDataStepKinds>().Subject;
        kinds.Find("Shop.tidy").Should().BeSameAs(kind);
        kinds.Keys.Should().Equal("Other.tidy", "Shop.tidy");
    }

    [Fact]
    public void A_host_with_no_module_that_adds_a_kind_has_an_empty_set()
    {
        var services = Build(new Mod("Shop"));

        services.Where(d => d.ServiceType == typeof(ModuleDataStepKinds)).Should().ContainSingle().Subject.ImplementationInstance
            .Should().BeOfType<ModuleDataStepKinds>().Which.Keys.Should().BeEmpty();
    }

    [Fact]
    public void A_module_that_adds_a_key_twice_stops_the_host_at_startup_and_the_message_names_it()
    {
        var act = () => Build(new Adds("Shop", s =>
        {
            s.AddKind("Shop.tidy", new Quiet());
            s.AddKind("Shop.tidy", new Quiet());
        }));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Shop'").And.Contain("'Shop.tidy'").And.Contain("already added");
    }

    [Fact]
    public void A_module_that_adds_a_key_core_has_stops_the_host_at_startup_and_the_message_names_it()
    {
        var act = () => Build(new Adds("Shop", s => s.AddKind("renameField", new Quiet())));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Shop'").And.Contain("'renameField'").And.Contain("core already owns");
    }

    [Fact]
    public void A_module_that_adds_a_key_outside_its_prefix_stops_the_host_at_startup()
    {
        var act = () => Build(new Adds("Shop", s => s.AddKind("Other.tidy", new Quiet())));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Shop'").And.Contain("'Other.tidy'");
    }
}
