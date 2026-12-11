using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace BarakoCMS.Tests.Features.Config.TestCases;

/// <summary>What the <c>tests</c> section declares about itself to the config engine (#1205).</summary>
public class TestCaseProviderShapeTests
{
    private static IConfigProvider Provider() =>
        new TestCaseConfigProvider(null!, new ConfigurationBuilder().Build());

    [Fact]
    public void The_section_is_named_tests()
    {
        Provider().Section.Should().Be("tests");
    }

    [Fact]
    public void The_section_is_read_and_written_with_manage_config()
    {
        Provider().ReadCapability.Should().Be(SystemCapabilities.ManageConfig);
        Provider().WriteCapability.Should().Be(SystemCapabilities.ManageConfig);
    }

    [Fact]
    public void The_section_is_exported_by_default_and_a_seed_file_may_carry_it()
    {
        Provider().ExportsByDefault.Should().BeTrue();
        Provider().AppliesAsHost.Should().BeTrue("applying cases needs no signed-in caller");
        Provider().PlanShowsStoredValues.Should().BeTrue();
    }
}
