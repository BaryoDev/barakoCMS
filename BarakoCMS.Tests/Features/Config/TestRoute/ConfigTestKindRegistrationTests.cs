// Aliased: Microsoft.Extensions.DependencyInjection also ships a ServiceCollectionExtensions.
using Host = barakoCMS.Extensions.ServiceCollectionExtensions;
using System.Text.Json;
using barakoCMS.Features.Config.Test;
using barakoCMS.Modules;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// The names a module may give a kind of expected outcome or of event, and what the host does with a module that breaks
/// them: the same rules as for the actions a module adds, and a refusal at startup that names the module and the key.
/// </summary>
[Collection(nameof(GlobalLoggerCollection))]
public sealed class ConfigTestKindRegistrationTests
{
    private sealed class Mod(string name) : IBarakoModule
    {
        public string Name { get; } = name;
    }

    private sealed class Quiet : IConfigTestExpectation, IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement value) => [];

        public Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ConfigTestDifference>>([]);

        public Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private static IModuleConfigTests For(ModuleConfigTestRegistry registry, string module) => registry.For(new Mod(module));

    [Fact]
    public void A_prefixed_key_registers_and_is_found_by_its_key_and_by_no_other()
    {
        var registry = new ModuleConfigTestRegistry();
        var kind = new Quiet();
        var tests = For(registry, "Shop");

        tests.AddExpectation("Shop.sent", kind);
        tests.AddEvent("Shop.close", kind);

        registry.Kinds.Expectation("Shop.sent").Should().BeSameAs(kind);
        registry.Kinds.Event("Shop.close").Should().BeSameAs(kind);
        registry.Kinds.Expectation("Shop.other").Should().BeNull();
        registry.Kinds.Event("Shop.sent").Should().BeNull("an expectation is not an event");
        registry.Kinds.EventNames.Should().Equal("Shop.close");
    }

    [Theory]
    [InlineData("sent")]
    [InlineData("Other.sent")]
    [InlineData("Shop.")]
    [InlineData("")]
    [InlineData("shop.sent")]
    public void A_key_outside_the_module_prefix_is_refused_for_an_expectation_and_for_an_event(string key)
    {
        var expectation = () => For(new ModuleConfigTestRegistry(), "Shop").AddExpectation(key, new Quiet());
        var raised = () => For(new ModuleConfigTestRegistry(), "Shop").AddEvent(key, new Quiet());

        expectation.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("starts with 'Shop.'");
        raised.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("starts with 'Shop.'");
    }

    [Theory]
    [InlineData("emails")]
    [InlineData("sms")]
    [InlineData("requests")]
    [InlineData("entries")]
    [InlineData("runs")]
    [InlineData("queries")]
    [InlineData("created")]
    [InlineData("published")]
    [InlineData("builds")]
    [InlineData("none")]
    [InlineData("skipped")]
    public void A_key_core_reads_in_expect_cannot_be_taken(string core)
    {
        // A module named after the key would pass the prefix test if it had a dot, so the clash check has to say it first.
        var act = () => For(new ModuleConfigTestRegistry(), core).AddExpectation(core, new Quiet());

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain($"'{core}', which core already owns");
    }

    [Theory]
    [InlineData("save")]
    [InlineData("transition")]
    [InlineData("schedule")]
    public void A_name_of_an_event_core_has_cannot_be_taken(string core)
    {
        var act = () => For(new ModuleConfigTestRegistry(), core).AddEvent(core, new Quiet());

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain($"'{core}', which core already owns");
    }

    [Fact]
    public void A_key_that_was_added_before_is_refused_and_the_message_names_the_module_and_the_key()
    {
        var registry = new ModuleConfigTestRegistry();
        var tests = For(registry, "Shop");
        tests.AddExpectation("Shop.sent", new Quiet());
        tests.AddEvent("Shop.close", new Quiet());

        var expectation = () => For(registry, "Shop").AddExpectation("Shop.sent", new Quiet());
        var raised = () => For(registry, "Shop").AddEvent("Shop.close", new Quiet());

        expectation.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Shop'").And.Contain("'Shop.sent'").And.Contain("already added");
        raised.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Shop.close'").And.Contain("already added");
        registry.Kinds.EventNames.Should().Equal("Shop.close");
    }

    private sealed class Adds(string name, Action<IModuleConfigTests> add) : IBarakoModule
    {
        public string Name { get; } = name;

        public void ConfigureConfigTests(IModuleConfigTests tests) => add(tests);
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
    public void The_host_gives_the_kinds_a_module_adds_to_the_one_set_the_route_reads()
    {
        var kind = new Quiet();
        var services = Build(new Adds("Shop", t =>
        {
            t.AddExpectation("Shop.sent", kind);
            t.AddEvent("Shop.close", kind);
        }));

        var kinds = services.Where(d => d.ServiceType == typeof(ConfigTestKinds)).Should().ContainSingle().Subject.ImplementationInstance
            .Should().BeOfType<ConfigTestKinds>().Subject;
        kinds.Expectation("Shop.sent").Should().BeSameAs(kind);
        kinds.Event("Shop.close").Should().BeSameAs(kind);
    }

    [Fact]
    public void A_module_that_adds_a_key_twice_stops_the_host_at_startup_and_the_message_names_it()
    {
        var act = () => Build(new Adds("Shop", t =>
        {
            t.AddExpectation("Shop.sent", new Quiet());
            t.AddExpectation("Shop.sent", new Quiet());
        }));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Shop'").And.Contain("'Shop.sent'").And.Contain("already added");
    }

    [Fact]
    public void A_module_that_adds_a_key_core_reads_stops_the_host_at_startup_and_the_message_names_it()
    {
        var act = () => Build(new Adds("Shop", t => t.AddExpectation("emails", new Quiet())));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Shop'").And.Contain("'emails'").And.Contain("core already owns");
    }

    [Fact]
    public void A_module_that_adds_an_event_outside_its_prefix_stops_the_host_at_startup()
    {
        var act = () => Build(new Adds("Shop", t => t.AddEvent("Other.close", new Quiet())));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Shop'").And.Contain("'Other.close'");
    }

    [Fact]
    public void A_check_that_throws_is_logged_by_its_type_and_not_by_its_text()
    {
        var lines = new List<string>();
        var previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try
        {
            ConfigTestModuleKinds.Problems("Bad.kind", () => throw new InvalidOperationException(ConfigKindsModule.Secret));
        }
        finally
        {
            Serilog.Log.Logger = previous;
        }

        lines.Should().ContainSingle().Which.Should().Contain("InvalidOperationException").And.Contain("Bad.kind");
        lines.Should().NotContain(l => l.Contains(ConfigKindsModule.Secret, StringComparison.Ordinal));
    }

    private sealed class Lines(List<string> lines) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => lines.Add(logEvent.RenderMessage() + (logEvent.Exception?.Message ?? string.Empty));
    }
}
