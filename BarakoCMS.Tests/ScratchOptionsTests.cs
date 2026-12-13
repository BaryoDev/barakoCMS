using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>Every scratch setting has a default, and a value outside its bound stops the host at start with a message naming the key.</summary>
public class ScratchOptionsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();

    [Fact]
    public void With_nothing_set_the_defaults_apply()
    {
        var options = ScratchOptions.From(Config());

        options.MaxRunning.Should().Be(1);
        options.RunTimeout.Should().Be(TimeSpan.FromSeconds(120));
        options.JanitorInterval.Should().Be(TimeSpan.FromSeconds(60));
        options.JanitorBatch.Should().Be(5);
        options.StuckAfterPasses.Should().Be(5);
    }

    [Fact]
    public void The_default_batch_leaves_room_above_the_cap_for_stuck_rows()
    {
        ScratchOptions.From(Config((ScratchOptions.MaxRunningKey, "8"))).JanitorBatch.Should().Be(16);
        ScratchOptions.From(Config((ScratchOptions.MaxRunningKey, "1"))).JanitorBatch.Should().Be(5);
        ScratchOptions.From(Config((ScratchOptions.MaxRunningKey, "3"))).JanitorBatch.Should().Be(6);
        ScratchOptions.From(Config((ScratchOptions.MaxRunningKey, "3"), (ScratchOptions.JanitorBatchKey, "3"))).JanitorBatch.Should().Be(3, "a set value is kept");
    }

    [Fact]
    public void A_batch_below_the_cap_is_refused_and_the_message_names_both_keys()
    {
        var act = () => ScratchOptions.From(Config((ScratchOptions.MaxRunningKey, "4"), (ScratchOptions.JanitorBatchKey, "3")));

        act.Should().Throw<InvalidOperationException>().WithMessage($"{ScratchOptions.JanitorBatchKey} must be at least {ScratchOptions.MaxRunningKey}*");
    }

    [Theory]
    [InlineData(ScratchOptions.MaxRunningKey, "0")]
    [InlineData(ScratchOptions.MaxRunningKey, "9")]
    [InlineData(ScratchOptions.RunTimeoutSecondsKey, "0")]
    [InlineData(ScratchOptions.RunTimeoutSecondsKey, "301")]
    [InlineData(ScratchOptions.JanitorSecondsKey, "4")]
    [InlineData(ScratchOptions.JanitorSecondsKey, "86401")]
    [InlineData(ScratchOptions.JanitorBatchKey, "0")]
    [InlineData(ScratchOptions.JanitorBatchKey, "101")]
    [InlineData(ScratchOptions.StuckAfterPassesKey, "0")]
    [InlineData(ScratchOptions.StuckAfterPassesKey, "1001")]
    public void A_value_outside_its_bound_is_refused_and_the_message_names_the_key(string key, string value)
    {
        var act = () => ScratchOptions.From(Config((key, value)));

        act.Should().Throw<InvalidOperationException>().WithMessage($"{key} must be between*{value}*");
    }

    [Theory]
    [InlineData(ScratchOptions.MaxRunningKey, "1")]
    [InlineData(ScratchOptions.MaxRunningKey, "8")]
    [InlineData(ScratchOptions.RunTimeoutSecondsKey, "1")]
    [InlineData(ScratchOptions.RunTimeoutSecondsKey, "300")]
    [InlineData(ScratchOptions.JanitorSecondsKey, "5")]
    [InlineData(ScratchOptions.JanitorSecondsKey, "86400")]
    [InlineData(ScratchOptions.JanitorBatchKey, "1")]
    [InlineData(ScratchOptions.JanitorBatchKey, "100")]
    [InlineData(ScratchOptions.StuckAfterPassesKey, "1")]
    [InlineData(ScratchOptions.StuckAfterPassesKey, "1000")]
    public void A_value_on_the_bound_is_accepted(string key, string value) =>
        ((Action)(() => ScratchOptions.From(Config((key, value))))).Should().NotThrow();

    [Fact]
    public void The_scratch_options_and_the_test_case_options_do_not_read_each_others_keys()
    {
        var scratchOnly = Config((ScratchOptions.MaxRunningKey, "99"), (ScratchOptions.StuckAfterPassesKey, "0"));
        var casesOnly = Config(
            (barakoCMS.Features.Config.TestCases.ConfigTestOptions.MaxCasesStoredKey, "0"),
            (barakoCMS.Features.Config.TestCases.ConfigTestOptions.MaxEntriesPerCaseKey, "5000"));

        var cases = () => barakoCMS.Features.Config.TestCases.ConfigTestOptions.From(scratchOnly);
        var scratch = () => ScratchOptions.From(casesOnly);

        cases.Should().NotThrow("a bad scratch setting is not a test case setting");
        scratch.Should().NotThrow("a bad test case setting is not a scratch setting");
        scratch().MaxRunning.Should().Be(1);
        cases().MaxCasesStored.Should().Be(barakoCMS.Features.Config.TestCases.ConfigTestOptions.DefaultMaxCasesStored);
    }
}
