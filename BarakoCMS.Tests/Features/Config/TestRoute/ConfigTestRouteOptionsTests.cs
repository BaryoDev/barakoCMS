using barakoCMS.Features.Config.Test;
using barakoCMS.Features.Config.TestCases;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// The bounds of the test route: the defaults turn it on with room for a normal case, and a value out of range stops the
/// host at start instead of being clamped.
/// </summary>
public class ConfigTestRouteOptionsTests
{
    private static IConfiguration Settings(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void With_nothing_set_the_route_is_on_and_a_call_runs_25_cases_of_50_actions_in_20_seconds_each()
    {
        var options = ConfigTestRouteOptions.From(Settings());

        options.Enabled.Should().BeTrue();
        (options.MaxCasesPerRun, options.MaxActionsPerCase, options.CaseTimeout).Should().Be((25, 50, TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void Requiring_the_cases_on_apply_is_off_unless_the_setting_turns_it_on()
    {
        ConfigTestRouteOptions.From(Settings()).RequireOnApply.Should().BeFalse();
        ConfigTestRouteOptions.From(Settings((ConfigTestRouteOptions.RequireOnApplyKey, "false"))).RequireOnApply.Should().BeFalse();
        ConfigTestRouteOptions.From(Settings((ConfigTestRouteOptions.RequireOnApplyKey, "true"))).RequireOnApply.Should().BeTrue();
    }

    [Fact]
    public void A_value_in_range_is_read_and_the_ceiling_is_allowed()
    {
        var read = ConfigTestRouteOptions.From(Settings(
            (ConfigTestRouteOptions.EnabledKey, "false"), (ConfigTestRouteOptions.MaxCasesPerRunKey, "3"),
            (ConfigTestRouteOptions.MaxActionsPerCaseKey, "4"), (ConfigTestRouteOptions.CaseTimeoutSecondsKey, "5")));
        var ceiling = ConfigTestRouteOptions.From(Settings(
            (ConfigTestRouteOptions.MaxCasesPerRunKey, "100"), (ConfigTestRouteOptions.MaxActionsPerCaseKey, "500"),
            (ConfigTestRouteOptions.CaseTimeoutSecondsKey, "120")));

        (read.Enabled, read.MaxCasesPerRun, read.MaxActionsPerCase, read.CaseTimeout).Should().Be((false, 3, 4, TimeSpan.FromSeconds(5)));
        (ceiling.MaxCasesPerRun, ceiling.MaxActionsPerCase, ceiling.CaseTimeout).Should().Be((100, 500, TimeSpan.FromSeconds(120)));
    }

    [Theory]
    [InlineData("Config:Tests:MaxCasesPerRun", "0")]
    [InlineData("Config:Tests:MaxCasesPerRun", "101")]
    [InlineData("Config:Tests:MaxActionsPerCase", "0")]
    [InlineData("Config:Tests:MaxActionsPerCase", "501")]
    [InlineData("Config:Tests:CaseTimeoutSeconds", "0")]
    [InlineData("Config:Tests:CaseTimeoutSeconds", "121")]
    public void A_value_out_of_range_is_refused_naming_the_setting(string key, string value)
    {
        var read = () => ConfigTestRouteOptions.From(Settings((key, value)));

        read.Should().Throw<InvalidOperationException>().WithMessage($"{key} is {value}*");
    }

    [Fact]
    public async Task The_check_that_runs_at_start_refuses_a_route_value_out_of_range()
    {
        var bad = new ConfigTestOptionsCheck(Settings((ConfigTestRouteOptions.MaxActionsPerCaseKey, "9000")));

        var start = () => bad.StartAsync(TestContext.Current.CancellationToken);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*MaxActionsPerCase*");
    }
}
