using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The scratch slug rule lives in one place, and a handle with the reserved start is refused wherever a handle is checked.
/// </summary>
public class ScratchTenantsTests
{
    [Theory]
    [InlineData("cfgtest-abc", true)]
    [InlineData("cfgtest-", true)]
    [InlineData("cfgtest", false)]
    [InlineData("acme-cfgtest-club", false)]
    [InlineData("xcfgtest-abc", false)]
    [InlineData("CFGTEST-abc", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsScratch_is_true_only_for_the_prefix_at_the_start(string? slug, bool expected) =>
        ScratchTenants.IsScratch(slug).Should().Be(expected);

    [Fact]
    public void A_new_slug_is_scratch_unique_and_long_enough_to_guess_no_other()
    {
        var slugs = Enumerable.Range(0, 50).Select(_ => ScratchTenants.NewSlug()).ToList();

        slugs.Should().OnlyContain(s => ScratchTenants.IsScratch(s));
        slugs.Distinct().Should().HaveCount(50);
        slugs.Should().OnlyContain(s => s.Length == ScratchTenants.Prefix.Length + ScratchTenants.SuffixLength);
    }

    [Theory]
    [InlineData("cfgtest-abc")]
    [InlineData("cfgtest-a1b2c3d4e5f6a7b8c9d0")]
    public void A_handle_that_starts_with_the_reserved_prefix_is_not_valid(string handle) =>
        TenantHandles.IsValidHandle(handle).Should().BeFalse("a scratch tenant is made by the host and never by a caller");

    [Theory]
    [InlineData("acme-cfgtest-club")]
    [InlineData("cfgtests-club")]
    [InlineData("cfg-test-club")]
    public void A_handle_that_holds_the_prefix_text_elsewhere_stays_valid(string handle) =>
        TenantHandles.IsValidHandle(handle).Should().BeTrue();

    [Fact]
    public void A_slug_made_for_a_run_is_never_a_valid_handle() =>
        TenantHandles.IsValidHandle(ScratchTenants.NewSlug()).Should().BeFalse();
}
