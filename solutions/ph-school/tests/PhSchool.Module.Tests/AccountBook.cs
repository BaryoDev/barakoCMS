using System.Globalization;
using FluentAssertions;

namespace PhSchool.Module.Tests;

/// <summary>What each family and programme owes, added up in whole centavos from what the test sent. It uses nothing of the product.</summary>
internal sealed class AccountBook
{
    private readonly List<(Guid Learner, string On, long Family, long Subsidy)> _lines = [];

    public int Lines => _lines.Count;

    public IEnumerable<Guid> Learners => _lines.Select(l => l.Learner).Distinct();

    public void Charge(Guid learner, string on, long centavos) => _lines.Add((learner, on, centavos, 0));

    public void Discount(Guid learner, string on, long centavos) => _lines.Add((learner, on, -centavos, 0));

    /// <summary>The programme takes over a part of what the family owes.</summary>
    public void Subsidy(Guid learner, string on, long centavos) => _lines.Add((learner, on, -centavos, centavos));

    public void Paid(Guid learner, string on, long centavos) => _lines.Add((learner, on, -centavos, 0));

    public void PaidByProgramme(Guid learner, string on, long centavos) => _lines.Add((learner, on, 0, -centavos));

    /// <summary>Money given back, or a payment that was voided.</summary>
    public void TakenBack(Guid learner, string on, long centavos) => _lines.Add((learner, on, centavos, 0));

    public (long Family, long Subsidy, int Lines) Of(Guid learner, string asOf)
    {
        var until = _lines.Where(l => l.Learner == learner && string.CompareOrdinal(l.On, asOf) <= 0).ToList();
        return (until.Sum(l => l.Family), until.Sum(l => l.Subsidy), until.Count);
    }

    /// <summary>Compares every statement of these days with the book, to the centavo.</summary>
    public async Task ShouldEqualTheStatementsAsync(TestSchool school, params string[] days)
    {
        Learners.Should().NotBeEmpty();
        foreach (var learner in Learners)
        {
            foreach (var day in days)
            {
                var statement = await TestSchool.ReadAsync(school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf={day}");
                var said = (Centavos(statement.GetProperty("familyOwes").GetRawText()), Centavos(statement.GetProperty("subsidyOwes").GetRawText()), statement.GetProperty("lines").GetArrayLength());
                said.Should().Be(Of(learner, day), "the statement of {0} on {1} equals the sum made by hand", learner, day);
            }
        }
    }

    public static decimal Pesos(long centavos) => centavos / 100m;

    private static long Centavos(string pesos)
    {
        var centavos = decimal.Parse(pesos, CultureInfo.InvariantCulture) * 100;
        centavos.Should().Be(decimal.Truncate(centavos));
        return (long)centavos;
    }
}
