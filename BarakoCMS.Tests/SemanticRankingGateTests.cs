using BarakoCMS.AI;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The numbers that bound how long and how many database rankings of semantic search run: their defaults,
/// how they bind from configuration, what the host refuses at start, and what the gate that counts places does.
/// </summary>
public class SemanticRankingGateTests
{
    private static SemanticRankingGate Gate(int perTenant, int total) =>
        new(Options.Create(new AiOptions
        {
            SemanticSearchMaxConcurrentPerTenant = perTenant,
            SemanticSearchMaxConcurrent = total,
        }));

    private static ServiceProvider ServicesWith(Dictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        new AiModule().ConfigureServices(services, config);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_defaults_are_five_seconds_two_a_tenant_and_eight_in_the_process()
    {
        var options = new AiOptions();

        options.SemanticSearchTimeoutSeconds.Should().Be(5);
        options.SemanticSearchMaxConcurrentPerTenant.Should().Be(2);
        options.SemanticSearchMaxConcurrent.Should().Be(8);
        AiOptions.MaxSemanticSearchTimeoutSeconds.Should().Be(300);
    }

    [Fact]
    public void The_settings_bind_from_the_module_section_and_the_gate_takes_its_numbers_from_them()
    {
        using var services = ServicesWith(new()
        {
            ["SemanticSearchTimeoutSeconds"] = "7",
            ["SemanticSearchMaxConcurrentPerTenant"] = "1",
            ["SemanticSearchMaxConcurrent"] = "3",
        });

        var options = services.GetRequiredService<IOptions<AiOptions>>().Value;
        options.SemanticSearchTimeoutSeconds.Should().Be(7);
        options.SemanticSearchMaxConcurrentPerTenant.Should().Be(1);
        options.SemanticSearchMaxConcurrent.Should().Be(3);

        var gate = services.GetRequiredService<SemanticRankingGate>();
        var first = gate.TryEnter("a");
        first.Should().NotBeNull();
        gate.TryEnter("a").Should().BeNull("the bound read from configuration is one place a tenant");
        gate.TryEnter("b").Should().NotBeNull();
        gate.TryEnter("c").Should().NotBeNull();
        gate.TryEnter("d").Should().BeNull("the bound read from configuration is three places in all");
    }

    [Theory]
    [InlineData("SemanticSearchTimeoutSeconds", "0", "SemanticSearchTimeoutSeconds")]
    [InlineData("SemanticSearchTimeoutSeconds", "-1", "SemanticSearchTimeoutSeconds")]
    [InlineData("SemanticSearchTimeoutSeconds", "301", "SemanticSearchTimeoutSeconds")]
    [InlineData("SemanticSearchMaxConcurrentPerTenant", "0", "concurrency")]
    [InlineData("SemanticSearchMaxConcurrent", "0", "concurrency")]
    public void A_setting_outside_its_range_is_refused_when_the_options_are_read(string key, string value, string named)
    {
        using var services = ServicesWith(new() { [key] = value });

        var read = () => services.GetRequiredService<IOptions<AiOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().WithMessage($"*{named}*");
    }

    [Fact]
    public void A_tenant_at_its_number_is_refused_and_another_tenant_is_not()
    {
        var gate = Gate(perTenant: 2, total: 8);

        using var one = gate.TryEnter("a");
        using var two = gate.TryEnter("a");
        one.Should().NotBeNull();
        two.Should().NotBeNull();

        gate.TryEnter("a").Should().BeNull("a third search of the tenant has no place");
        using var other = gate.TryEnter("b");
        other.Should().NotBeNull("the count is per tenant");
        gate.HeldBy("a").Should().Be(2);
        gate.HeldBy("b").Should().Be(1);
    }

    [Fact]
    public void The_whole_process_at_its_number_refuses_a_tenant_that_holds_none()
    {
        var gate = Gate(perTenant: 2, total: 2);

        using var one = gate.TryEnter("a");
        using var two = gate.TryEnter("b");
        one.Should().NotBeNull();
        two.Should().NotBeNull();

        gate.TryEnter("c").Should().BeNull("two places are held in all and the tenant holds none");
        gate.Held.Should().Be(2);
    }

    [Fact]
    public void A_place_given_back_is_given_back_once_and_the_next_search_gets_in()
    {
        var gate = Gate(perTenant: 1, total: 1);

        var place = gate.TryEnter("a");
        place.Should().NotBeNull();
        gate.TryEnter("a").Should().BeNull();

        place!.Dispose();
        place.Dispose();

        gate.Held.Should().Be(0, "a second dispose gives back nothing");
        gate.HeldBy("a").Should().Be(0);
        using var next = gate.TryEnter("a");
        next.Should().NotBeNull();
        gate.TryEnter("a").Should().BeNull("the double dispose did not free a place that is held now");
    }
}
