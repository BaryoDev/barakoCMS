using FluentAssertions;
using Xunit;

namespace PhSchool.Rules.Tests;

public class CentavosTests
{
    [Fact]
    public void An_amount_with_a_third_decimal_is_refused()
    {
        Action convert = () => Centavos.FromPesos(10.005m);

        convert.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Pesos_convert_to_whole_centavos_and_back()
    {
        Centavos amount = Centavos.FromPesos(12_345.67m);

        amount.Value.Should().Be(1_234_567);
        amount.Pesos.Should().Be(12_345.67m);
    }
}
