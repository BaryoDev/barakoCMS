using FluentAssertions;
using PhSchool.Rules.Model;
using Xunit;

namespace PhSchool.Rules.Tests;

public class FilipinoNameOrderTests
{
    [Fact]
    public void N_with_a_tilde_comes_after_n_and_other_accents_do_not_count()
    {
        string[] names = ["Ñoño, B", "Peña, C", "Penz, A", "Ocampo, C", "Nzuma, A", "Álvarez, F", "Abad, G", "Azul, A", "de la Cruz, H", "Dela Cruz, I", "Cruz-Santos, A", "Cruz, Z"];

        names.Order(FilipinoNameOrder.Instance).Should().Equal(
            "Abad, G", "Álvarez, F", "Azul, A", "Cruz, Z", "Cruz-Santos, A", "de la Cruz, H", "Dela Cruz, I", "Nzuma, A", "Ñoño, B", "Ocampo, C", "Penz, A", "Peña, C");
    }

    [Fact]
    public void Both_ways_to_write_the_letter_sort_the_same()
    {
        FilipinoNameOrder.Instance.Compare("Pen\u0303a, A", "Peña, B").Should().BeNegative();
        FilipinoNameOrder.Instance.Compare("Pen\u0303a, B", "Peña, A").Should().BePositive();
        FilipinoNameOrder.Instance.Compare("PE\u0301REZ, A", "Perez, B").Should().BeNegative();
        FilipinoNameOrder.Instance.Compare("Peña", "Peña").Should().Be(0);
        FilipinoNameOrder.Instance.Compare(null, "Abad").Should().BeNegative();
    }

    [Fact]
    public void It_needs_no_culture_data()
    {
        // In the browser build every culture is the invariant one, where a plain comparison puts ñ after z.
        System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            new[] { "Zamora", "Ñoño", "Ocampo", "Nieva" }.Order(FilipinoNameOrder.Instance).Should().Equal("Nieva", "Ñoño", "Ocampo", "Zamora");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }
}
