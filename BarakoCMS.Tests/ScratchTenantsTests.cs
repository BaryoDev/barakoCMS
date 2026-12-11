using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The scratch slug rule lives in one place and is exact, and no slug it can make is a handle a tenant could hold, so
/// nothing a released consumer can register is refused because of it.
/// </summary>
public class ScratchTenantsTests
{
    private const string Hex = "0123456789abcdef0123";

    [Theory]
    [InlineData("cfgtest_0123456789abcdef0123", true)]
    [InlineData("cfgtest_ffffffffffffffffffff", true)]
    [InlineData("cfgtest_0123456789abcdef012", false)]       // 19 characters
    [InlineData("cfgtest_0123456789abcdef01234", false)]     // 21 characters
    [InlineData("cfgtest_0123456789ABCDEF0123", false)]      // uppercase
    [InlineData("CFGTEST_0123456789abcdef0123", false)]      // prefix in another case
    [InlineData("cfgtest_0123456789abcdef012g", false)]      // not hexadecimal
    [InlineData(" cfgtest_0123456789abcdef0123", false)]     // padded
    [InlineData("cfgtest_0123456789abcdef0123 ", false)]
    [InlineData("xcfgtest_0123456789abcdef0123", false)]     // something before it
    [InlineData("cfgtest-0123456789abcdef0123", false)]      // the hyphen, which a handle can hold
    [InlineData("cfgtest_", false)]
    [InlineData("cfgtest", false)]
    [InlineData("acme-cfgtest-club", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsScratch_is_true_only_for_the_exact_shape(string? slug, bool expected) =>
        ScratchTenants.IsScratch(slug).Should().Be(expected);

    [Fact]
    public void A_new_slug_is_scratch_unique_and_the_shape_the_rule_accepts()
    {
        var slugs = Enumerable.Range(0, 50).Select(_ => ScratchTenants.NewSlug()).ToList();

        slugs.Should().OnlyContain(s => ScratchTenants.IsScratch(s));
        slugs.Distinct().Should().HaveCount(50);
        slugs.Should().OnlyContain(s => s.Length == ScratchTenants.Prefix.Length + ScratchTenants.SuffixLength);
    }

    [Fact]
    public void No_slug_the_rule_can_make_is_a_valid_handle_so_no_tenant_could_hold_one()
    {
        var slugs = Enumerable.Range(0, 200).Select(_ => ScratchTenants.NewSlug()).Append(ScratchTenants.Prefix + Hex);

        slugs.Should().OnlyContain(s => !TenantHandles.IsValidHandle(s), "the underscore is outside the handle format");
    }

    [Theory]
    [InlineData("cfgtest-0123456789abcdef0123")]
    [InlineData("cfgtest-abc")]
    [InlineData("cfgtest-club")]
    [InlineData("acme-cfgtest-club")]
    public void A_handle_made_of_the_same_text_with_a_hyphen_is_valid_as_it_is_on_master(string handle) =>
        TenantHandles.IsValidHandle(handle).Should().BeTrue();
}
