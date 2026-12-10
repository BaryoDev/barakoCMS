using barakoCMS.Features.Config.Packages;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// What a solution package needs of the server and its modules, checked with versions the test
/// hands in, so no case depends on the version this build happens to carry.
/// </summary>
public class PackageRequirementsTests
{
    private static readonly ModuleFact[] Modules =
    [
        new("Import", true, "2.1.0"),
        new("Files", true, null),
        new("Pages", false, "1.0.0"),
        new("Odd", true, "not-a-version"),
        new("Pre", true, "3.0.0-rc.1"),
    ];

    private static PackageRequires Needs(string? core = null, params (string Module, string Range)[] modules) => new()
    {
        Core = core,
        Modules = modules.ToDictionary(m => m.Module, m => m.Range, StringComparer.Ordinal),
    };

    [Fact]
    public void A_package_that_needs_nothing_is_always_satisfied()
    {
        PackageRequirements.Check(Needs(), "5.9.0", []).Should().BeEmpty();
    }

    [Fact]
    public void A_satisfied_package_reports_nothing()
    {
        var problems = PackageRequirements.Check(
            Needs(">=6.0.0 <7.0.0", ("Import", ">=2.0.0"), ("Files", string.Empty)), "6.2.1", Modules);

        problems.Should().BeEmpty();
    }

    [Theory]
    [InlineData("7.0.0")]
    [InlineData("5.9.0")]
    public void A_core_outside_the_range_is_refused_and_says_both_versions(string core)
    {
        var problems = PackageRequirements.Check(Needs(">=6.0.0 <7.0.0"), core, []);

        problems.Should().ContainSingle().Which.Should().Contain(">=6.0.0 <7.0.0").And.Contain(core);
    }

    [Fact]
    public void A_prerelease_core_does_not_satisfy_the_release_it_leads_to()
    {
        PackageRequirements.Check(Needs(">=6.0.0"), "6.0.0-rc.1", []).Should().ContainSingle();
        PackageRequirements.Check(Needs(">=6.0.0-rc.1"), "6.0.0-rc.1", []).Should().BeEmpty("the control: the range names the prerelease");
    }

    [Fact]
    public void A_range_that_ends_below_zero_of_the_next_major_keeps_its_prereleases_out()
    {
        PackageRequirements.Check(Needs(">=6.0.0 <7.0.0"), "7.0.0-rc.1", []).Should().BeEmpty("the control: plain precedence puts 7.0.0-rc.1 below 7.0.0");
        PackageRequirements.Check(Needs(">=6.0.0 <7.0.0-0"), "7.0.0-rc.1", []).Should().ContainSingle();
        PackageRequirements.Check(Needs(">=6.0.0 <7.0.0-0"), "7.0.0", []).Should().ContainSingle();
        PackageRequirements.Check(Needs(">=6.0.0 <7.0.0-0"), "6.5.0", []).Should().BeEmpty();
    }

    [Fact]
    public void A_build_commit_on_the_core_version_is_ignored()
    {
        PackageRequirements.Check(Needs(">=6.0.0"), "6.0.1+abc123", []).Should().BeEmpty();
    }

    [Fact]
    public void A_core_version_that_is_not_semver_is_said_and_not_guessed()
    {
        PackageRequirements.Check(Needs(">=6.0.0"), "unknown", []).Should().ContainSingle()
            .Which.Should().Contain("'unknown'").And.Contain("cannot be checked");
    }

    [Fact]
    public void A_module_that_is_not_installed_is_named()
    {
        PackageRequirements.Check(Needs(null, ("Nowhere", string.Empty)), "6.0.0", Modules).Should().ContainSingle()
            .Which.Should().Be("Module 'Nowhere' is not installed or not enabled.");
    }

    [Fact]
    public void A_module_that_is_installed_and_switched_off_is_refused_like_a_missing_one()
    {
        PackageRequirements.Check(Needs(null, ("Pages", string.Empty)), "6.0.0", Modules).Should().ContainSingle()
            .Which.Should().Be("Module 'Pages' is not installed or not enabled.");
    }

    [Fact]
    public void A_module_name_is_matched_exactly()
    {
        PackageRequirements.Check(Needs(null, ("import", string.Empty)), "6.0.0", Modules).Should().ContainSingle()
            .Which.Should().Contain("not installed");
    }

    [Fact]
    public void A_module_with_no_version_satisfies_an_empty_range_and_cannot_be_checked_against_one()
    {
        PackageRequirements.Check(Needs(null, ("Files", string.Empty)), "6.0.0", Modules).Should().BeEmpty();
        PackageRequirements.Check(Needs(null, ("Files", ">=1.0.0")), "6.0.0", Modules).Should().ContainSingle()
            .Which.Should().Contain("does not report a version").And.Contain(">=1.0.0");
    }

    [Fact]
    public void A_module_version_outside_the_range_is_refused_and_says_both()
    {
        var problems = PackageRequirements.Check(Needs(null, ("Import", ">=3.0.0")), "6.0.0", Modules);

        problems.Should().ContainSingle().Which.Should().Contain("Module 'Import' is 2.1.0").And.Contain(">=3.0.0");
    }

    [Fact]
    public void A_module_version_that_is_not_semver_cannot_be_checked()
    {
        PackageRequirements.Check(Needs(null, ("Odd", ">=1.0.0")), "6.0.0", Modules).Should().ContainSingle()
            .Which.Should().Contain("not-a-version").And.Contain("not a semantic version");
    }

    [Fact]
    public void A_prerelease_module_does_not_satisfy_the_release_it_leads_to()
    {
        PackageRequirements.Check(Needs(null, ("Pre", ">=3.0.0")), "6.0.0", Modules).Should().ContainSingle();
    }

    [Fact]
    public void Every_failed_requirement_gets_its_own_line_in_a_stable_order()
    {
        var problems = PackageRequirements.Check(
            Needs(">=9.0.0", ("Nowhere", string.Empty), ("Import", ">=3.0.0"), ("Files", ">=1.0.0")), "6.0.0", Modules);

        problems.Should().HaveCount(4);
        problems[0].Should().Contain("core");
        problems[1].Should().Contain("'Files'");
        problems[2].Should().Contain("'Import'");
        problems[3].Should().Contain("'Nowhere'");
    }
}
