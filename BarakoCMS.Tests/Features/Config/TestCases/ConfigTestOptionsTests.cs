using barakoCMS.Features.Config.TestCases;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace BarakoCMS.Tests.Features.Config.TestCases;

/// <summary>
/// The bounds on stored test cases (#1205): the defaults leave a tenant without cases as it is, and a
/// value out of range stops the host at start instead of being clamped.
/// </summary>
public class ConfigTestOptionsTests
{
    private static IConfiguration Settings(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void With_nothing_set_a_tenant_holds_200_cases_of_20_entries_each()
    {
        var options = ConfigTestOptions.From(Settings());

        options.MaxCasesStored.Should().Be(200);
        options.MaxEntriesPerCase.Should().Be(20);
    }

    [Fact]
    public void A_value_in_range_is_read_and_the_ceiling_is_allowed()
    {
        var read = ConfigTestOptions.From(Settings((ConfigTestOptions.MaxCasesStoredKey, "7"), (ConfigTestOptions.MaxEntriesPerCaseKey, "3")));
        var ceiling = ConfigTestOptions.From(Settings((ConfigTestOptions.MaxCasesStoredKey, "1000"), (ConfigTestOptions.MaxEntriesPerCaseKey, "100")));

        (read.MaxCasesStored, read.MaxEntriesPerCase).Should().Be((7, 3));
        (ceiling.MaxCasesStored, ceiling.MaxEntriesPerCase).Should().Be((1000, 100));
    }

    [Theory]
    [InlineData("Config:Tests:MaxCasesStored", "0")]
    [InlineData("Config:Tests:MaxCasesStored", "-5")]
    [InlineData("Config:Tests:MaxCasesStored", "1001")]
    [InlineData("Config:Tests:MaxEntriesPerCase", "0")]
    [InlineData("Config:Tests:MaxEntriesPerCase", "101")]
    public void A_value_out_of_range_is_refused_naming_the_setting(string key, string value)
    {
        var read = () => ConfigTestOptions.From(Settings((key, value)));

        read.Should().Throw<InvalidOperationException>().WithMessage($"{key} is {value}*");
    }

    [Fact]
    public async Task The_check_that_runs_at_start_refuses_a_value_out_of_range_and_passes_the_defaults()
    {
        var bad = new ConfigTestOptionsCheck(Settings((ConfigTestOptions.MaxCasesStoredKey, "5000")));
        var good = new ConfigTestOptionsCheck(Settings());

        await good.StartAsync(TestContext.Current.CancellationToken);
        var start = () => bad.StartAsync(TestContext.Current.CancellationToken);
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*MaxCasesStored*");
    }
}
