using FluentAssertions;
using PhSchool.Rules.Ledger;
using Xunit;
using static PhSchool.Rules.Tests.Ledger.LedgerSamples;

namespace PhSchool.Rules.Tests.Ledger;

public class InstalmentPlanTests
{
    [Fact]
    public void The_school_chooses_where_the_left_over_centavos_go()
    {
        DateOnly[] dates = [Day(1), Day(31), Day(61)];

        Amounts(InstalmentPlan.Split(new Centavos(1_001), dates, RemainderPlacement.FirstInstalments)).Should().Equal(334, 334, 333);
        Amounts(InstalmentPlan.Split(new Centavos(1_001), dates, RemainderPlacement.LastInstalment)).Should().Equal(333, 333, 335);
    }

    [Fact]
    public void The_down_payment_comes_off_before_the_split()
    {
        InstalmentPlan plan = InstalmentPlan.Split(
            new Centavos(1_000), [Day(31), Day(61)], RemainderPlacement.LastInstalment, new DownPayment(Day(1), new Centavos(301)));

        Amounts(plan).Should().Equal(301, 349, 350);
        plan.Instalments[0].Should().Be(new Instalment(0, Day(1), new Centavos(301)));
    }

    [Fact]
    public void A_plan_that_cannot_work_is_refused()
    {
        Refuses(() => InstalmentPlan.Split(new Centavos(1), [], RemainderPlacement.LastInstalment));
        Refuses(() => InstalmentPlan.Split(new Centavos(-1), [Day(1)], RemainderPlacement.LastInstalment));
        Refuses(() => InstalmentPlan.Split(new Centavos(9), [Day(2), Day(2)], RemainderPlacement.LastInstalment));
        Refuses(() => InstalmentPlan.Split(new Centavos(9), [Day(2)], RemainderPlacement.LastInstalment, new DownPayment(Day(1), new Centavos(10))));
        Refuses(() => InstalmentPlan.Split(new Centavos(9), [Day(2)], RemainderPlacement.LastInstalment, new DownPayment(Day(3), new Centavos(1))));
    }

    [Fact]
    public void A_split_always_sums_to_the_total()
    {
        var random = new Random(20270601);
        for (int run = 0; run < 5_000; run++)
        {
            long total = random.Next(10) == 0 ? random.NextInt64(0, 20) : random.NextInt64(0, 100_000_000);
            int count = random.Next(1, 13);
            DateOnly[] dates = [.. Enumerable.Range(1, count).Select(i => Day(i * 30))];
            RemainderPlacement placement = random.Next(2) == 0 ? RemainderPlacement.FirstInstalments : RemainderPlacement.LastInstalment;
            DownPayment? down = random.Next(2) == 0 ? new DownPayment(Day(1), new Centavos(random.NextInt64(0, total + 1))) : null;

            long[] amounts = Amounts(InstalmentPlan.Split(new Centavos(total), dates, placement, down));

            long sum = 0;
            foreach (long amount in amounts)
            {
                sum += amount;
            }

            Assert.Equal(count + (down is null ? 0 : 1), amounts.Length);
            Assert.Equal(total, sum);
            Assert.All(amounts, amount => Assert.True(amount >= 0));
        }
    }

    private static long[] Amounts(InstalmentPlan plan) => [.. plan.Instalments.Select(instalment => instalment.Amount.Value)];

    private static void Refuses(Func<InstalmentPlan> split) => split.Should().Throw<ArgumentException>();
}
