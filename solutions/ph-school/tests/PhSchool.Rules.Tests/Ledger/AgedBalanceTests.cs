using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Rules.Tests.Ledger.LedgerSamples;

namespace PhSchool.Rules.Tests.Ledger;

public class AgedBalanceTests
{
    [Theory]
    [InlineData(0, 100, 0, 0, 0, 0)]
    [InlineData(1, 0, 100, 0, 0, 0)]
    [InlineData(30, 0, 100, 0, 0, 0)]
    [InlineData(31, 0, 0, 100, 0, 0)]
    [InlineData(60, 0, 0, 100, 0, 0)]
    [InlineData(61, 0, 0, 0, 100, 0)]
    [InlineData(90, 0, 0, 0, 100, 0)]
    [InlineData(91, 0, 0, 0, 0, 100)]
    [InlineData(400, 0, 0, 0, 0, 100)]
    public void An_amount_is_in_the_age_of_the_days_since_it_was_due(int daysLate, long notDue, long to30, long to60, long to90, long over90)
    {
        StatementOfAccount statement = Statements.Build([Entry("a", LedgerEntryKind.Charge, 100)], "learner-a", Year, Day(1 + daysLate)).Value!;

        AgedBalance aged = AgedBalance.Of(statement);

        Assert.Equal((notDue, to30, to60, to90, over90), (aged.NotDue.Value, aged.Days1To30.Value, aged.Days31To60.Value, aged.Days61To90.Value, aged.Over90Days.Value));
        Assert.Equal(statement.Overdue, aged.Overdue);
    }

    [Fact]
    public void The_parts_come_to_the_balance_and_the_sum_of_many_accounts_loses_nothing()
    {
        var random = new Random(20270701);
        int[] filled = new int[7];
        for (int run = 0; run < 3_000; run++)
        {
            List<LedgerEntry> ledger = RandomLedger(random);
            DateOnly asOf = Day(random.Next(1, 400));
            RestoredSubsidyPolicy? restored = random.Next(2) == 0 ? null : RestoredSubsidyPolicy.DaysAfter(random.Next(0, 90));
            InstalmentPlan? plan = random.Next(2) == 0 ? null : InstalmentPlan.Split(
                new Centavos(random.NextInt64(0, 10_000_000)), [.. Enumerable.Range(1, random.Next(1, 11)).Select(i => Day(i * 30))], RemainderPlacement.FirstInstalments);
            List<StatementOfAccount> statements =
                [.. Enumerable.Range(0, 5).Select(i => Statements.Build(ledger, $"learner-{i}", Year, asOf, plan, restored).Value!)];

            AgedBalance sum = statements.Select(AgedBalance.Of).Aggregate(AgedBalance.Zero, (total, one) => total + one);

            foreach (AgedBalance one in statements.Select(AgedBalance.Of).Append(sum))
            {
                Assert.Equal(one.Balance, one.Charged - one.Less - one.Paid);
                Assert.Equal(one.Balance, one.NotDue + one.Overdue + one.DueDateNotDecided - one.Credit);
            }

            Assert.Equal(statements.Sum(s => s.Closing.Family.Value), sum.Balance.Value);
            Assert.Equal(statements.Sum(s => s.Overdue.Value), sum.Overdue.Value);
            Assert.Equal(statements.Sum(s => s.EarlierYears.Family.Value), sum.EarlierYears.Value);
            Centavos[] parts = [sum.NotDue, sum.Days1To30, sum.Days31To60, sum.Days61To90, sum.Over90Days, sum.DueDateNotDecided, sum.Credit];
            for (int i = 0; i < parts.Length; i++)
            {
                filled[i] += parts[i] > Centavos.Zero ? 1 : 0;
            }
        }

        Assert.All(filled, count => Assert.True(count > 50, $"The samples are too thin: {string.Join(", ", filled)}."));
    }
}
