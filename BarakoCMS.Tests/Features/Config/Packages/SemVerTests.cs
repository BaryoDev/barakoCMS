using barakoCMS.Features.Config.Packages;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The version and range a solution package states, read by a small parser and not a library, so the
/// grammar is pinned here: what is accepted, what is refused, and the order semver gives.
/// </summary>
public class SemVerTests
{
    private static SemVer V(string text)
    {
        SemVer.TryParse(text, out var version, out var why).Should().BeTrue($"'{text}' is a version: {why}");
        return version;
    }

    [Theory]
    [InlineData("0.0.0")]
    [InlineData("1.2.3")]
    [InlineData("999999999.999999999.999999999")]
    [InlineData("1.0.0-alpha")]
    [InlineData("1.0.0-rc.1")]
    [InlineData("1.0.0-0.3.7")]
    [InlineData("1.0.0-x-y-z.9")]
    public void A_semver_2_version_without_build_metadata_is_accepted(string text) =>
        SemVer.TryParse(text, out _, out _).Should().BeTrue();

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.2.3")]
    [InlineData("01.2.3")]
    [InlineData("1.02.3")]
    [InlineData("1.2.03")]
    [InlineData("1.a.3")]
    [InlineData("-1.2.3")]
    [InlineData("1.2.3 ")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3-a..b")]
    [InlineData("1.2.3-a_b")]
    [InlineData("1000000000.0.0")]
    public void A_text_that_is_not_strict_semver_is_refused(string text) =>
        SemVer.TryParse(text, out _, out var why).Should().BeFalse(why);

    [Theory]
    [InlineData("1.2.3+build")]
    [InlineData("1.2.3-rc.1+build.5")]
    public void Build_metadata_is_refused_and_named(string text)
    {
        SemVer.TryParse(text, out _, out var why).Should().BeFalse();
        why.Should().Contain("build metadata");
    }

    [Fact]
    public void A_version_longer_than_64_characters_is_refused()
    {
        var longest = "1.0.0-" + new string('a', SemVer.MaxLength - "1.0.0-".Length);
        longest.Length.Should().Be(SemVer.MaxLength);
        SemVer.TryParse(longest, out _, out _).Should().BeTrue("the control: 64 characters is allowed");
        SemVer.TryParse(longest + "a", out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Precedence_follows_the_order_the_semver_spec_lists()
    {
        // From section 11 of the semver 2.0 spec, lowest first.
        string[] ascending =
        [
            "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1",
            "1.0.0", "1.0.1", "1.9.0", "1.10.0", "2.0.0",
        ];

        for (var low = 0; low < ascending.Length; low++)
        {
            V(ascending[low]).CompareTo(V(ascending[low])).Should().Be(0);
            for (var high = low + 1; high < ascending.Length; high++)
            {
                V(ascending[low]).CompareTo(V(ascending[high])).Should().BeNegative($"{ascending[low]} sorts before {ascending[high]}");
                V(ascending[high]).CompareTo(V(ascending[low])).Should().BePositive($"{ascending[high]} sorts after {ascending[low]}");
            }
        }
    }

    [Theory]
    [InlineData(">=6.0.0 <7.0.0", "6.0.0", true)]
    [InlineData(">=6.0.0 <7.0.0", "6.9.9", true)]
    [InlineData(">=6.0.0 <7.0.0", "7.0.0", false)]
    [InlineData(">=6.0.0 <7.0.0", "5.9.0", false)]
    [InlineData(">=6.0.0", "6.0.0-rc.1", false)]
    [InlineData("<7.0.0", "7.0.0-rc.1", true)]
    [InlineData(">=1.0.0-rc.1", "1.0.0-rc.2", true)]
    [InlineData("=1.2.3", "1.2.3", true)]
    [InlineData("1.2.3", "1.2.3", true)]
    [InlineData("1.2.3", "1.2.4", false)]
    [InlineData(">1.0.0", "1.0.0", false)]
    [InlineData(">1.0.0", "1.0.1", true)]
    [InlineData("<=1.0.0", "1.0.0", true)]
    [InlineData("<=1.0.0", "1.0.1", false)]
    [InlineData("<1.0.0", "1.0.0", false)]
    [InlineData("  >=1.0.0   <2.0.0 ", "1.5.0", true)]
    public void A_range_holds_when_every_comparator_does(string range, string version, bool holds)
    {
        SemVerRange.TryParse(range, out var parsed, out var why).Should().BeTrue(why);
        parsed.Satisfies(V(version)).Should().Be(holds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(">=")]
    [InlineData(">=1.2")]
    [InlineData(">= 1.0.0")]
    [InlineData("~1.0.0")]
    [InlineData("^1.0.0")]
    [InlineData("1.x")]
    [InlineData("*")]
    [InlineData(">=1.0.0 || <2.0.0")]
    [InlineData(">>1.0.0")]
    [InlineData("=>1.0.0")]
    [InlineData(">=1.0.0+build")]
    public void A_range_outside_the_grammar_is_refused(string range) =>
        SemVerRange.TryParse(range, out _, out var why).Should().BeFalse(why);

    [Fact]
    public void A_range_holds_at_most_eight_comparators_and_64_characters()
    {
        SemVerRange.TryParse(string.Join(' ', Enumerable.Range(0, SemVerRange.MaxComparators).Select(i => $"<9.0.{i}")), out _, out var why8)
            .Should().BeTrue(why8, "the control: eight comparators are allowed");
        SemVerRange.TryParse(string.Join(' ', Enumerable.Range(0, SemVerRange.MaxComparators + 1).Select(i => $"<9.0.{i}")), out _, out _)
            .Should().BeFalse();

        var padded = ">=1.0.0" + new string(' ', SemVerRange.MaxLength - ">=1.0.0".Length - "<2.0.0".Length) + "<2.0.0";
        padded.Length.Should().Be(SemVerRange.MaxLength);
        SemVerRange.TryParse(padded, out _, out _).Should().BeTrue("the control: 64 characters is allowed");
        SemVerRange.TryParse(padded + " ", out _, out _).Should().BeFalse();
    }
}
