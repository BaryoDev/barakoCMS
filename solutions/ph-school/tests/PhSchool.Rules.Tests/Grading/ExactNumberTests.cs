using FluentAssertions;
using PhSchool.Rules.Grading;
using Xunit;

namespace PhSchool.Rules.Tests.Grading;

public class ExactNumberTests
{
    [Theory]
    [InlineData("74.4", 74)]
    [InlineData("74.49999999999999999999999999", 74)]
    [InlineData("74.5", 75)]
    [InlineData("75.5", 76)]
    [InlineData("0", 0)]
    public void An_exact_half_goes_up_and_less_than_a_half_goes_down(string value, int expected) =>
        ExactNumber.From(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).RoundToWhole(HalfRounding.Up).Should().Be(expected);

    [Fact]
    public void Each_way_to_round_a_half_gives_its_own_answer()
    {
        ExactNumber evenBelow = ExactNumber.From(74.5m);
        ExactNumber oddBelow = ExactNumber.From(75.5m);

        evenBelow.RoundToWhole(HalfRounding.Down).Should().Be(74);
        evenBelow.RoundToWhole(HalfRounding.ToEven).Should().Be(74);
        oddBelow.RoundToWhole(HalfRounding.Down).Should().Be(75);
        oddBelow.RoundToWhole(HalfRounding.ToEven).Should().Be(76);
    }

    [Fact]
    public void Sevenths_that_add_up_to_a_half_are_an_exact_half()
    {
        ExactNumber sum = (((ExactNumber)2 / 7) * 20) + (((ExactNumber)31 / 35) * 50) + ExactNumber.From(25.5m);

        sum.Should().Be(ExactNumber.From(75.5m));
        (((2m / 7m) * 100m * 20m / 100m) + ((31m / 35m) * 100m * 50m / 100m) + 25.5m).Should().BeLessThan(75.5m, "a decimal is cut after 28 digits, so it is not used");
    }

    [Fact]
    public void A_fraction_is_written_in_its_lowest_terms()
    {
        ((ExactNumber)10 / 4).ToString().Should().Be("5/2");
        ExactNumber.From(75.00m).ToString().Should().Be("75");
        default(ExactNumber).ToString().Should().Be("0");
        ExactNumber.From(79228162514264337593543950335m).ToString().Should().Be("79228162514264337593543950335");
    }
}
