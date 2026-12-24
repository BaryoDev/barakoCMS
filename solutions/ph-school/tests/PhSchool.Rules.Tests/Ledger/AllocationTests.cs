using FluentAssertions;
using PhSchool.Rules.Ledger;
using Xunit;
using static PhSchool.Rules.Tests.Ledger.LedgerSamples;

namespace PhSchool.Rules.Tests.Ledger;

public class AllocationTests
{
    [Fact]
    public void The_oldest_due_is_paid_first_whatever_the_order_given()
    {
        DueItem[] dues = [Due("late", 60, 100), Due("early", 1, 100), Due("middle", 30, 100)];

        Allocation allocation = Allocations.OldestDueFirst(dues, [Credit("p1", 150)]);

        allocation.Parts.Should().Equal(
            new AllocationPart("p1", "early", new Centavos(100)),
            new AllocationPart("p1", "middle", new Centavos(50)));
        allocation.Dues.Select(due => due.Remaining.Value).Should().Equal(0, 50, 100);
        allocation.CreditLeft.Should().Be(Centavos.Zero);
    }

    [Fact]
    public void An_overpayment_stays_as_credit_under_the_payment_that_made_it()
    {
        Allocation allocation = Allocations.OldestDueFirst([Due("only", 1, 100)], [Credit("p1", 70), Credit("p2", 70), Credit("p3", 5)]);

        allocation.Left.Should().Equal(Credit("p2", 40), Credit("p3", 5));
        allocation.CreditLeft.Value.Should().Be(45);
    }

    [Fact]
    public void An_allocation_never_makes_or_loses_a_centavo()
    {
        var random = new Random(20270602);
        for (int run = 0; run < 5_000; run++)
        {
            DueItem[] dues = [.. Enumerable.Range(0, random.Next(0, 10)).Select(i => Due($"d{i}", random.Next(1, 20), random.NextInt64(0, 1_000)))];
            CreditItem[] credits = [.. Enumerable.Range(0, random.Next(0, 10)).Select(i => Credit($"p{i}", random.NextInt64(0, 1_000)))];

            Allocation allocation = Allocations.OldestDueFirst(dues, credits);

            long owed = dues.Sum(due => due.Amount.Value);
            long given = credits.Sum(credit => credit.Amount.Value);
            long placed = allocation.Parts.Sum(part => part.Amount.Value);
            Assert.Equal(Math.Min(owed, given), placed);
            Assert.Equal(given, placed + allocation.CreditLeft.Value);
            Assert.Equal(owed, placed + allocation.Dues.Sum(due => due.Remaining.Value));
            Assert.Equal(dues.Length, allocation.Dues.Count);
            foreach (DueStatus due in allocation.Dues)
            {
                Assert.Equal(due.Paid.Value, allocation.Parts.Where(part => part.DueId == due.Due.Id).Sum(part => part.Amount.Value));
                Assert.InRange(due.Paid.Value, 0, due.Due.Amount.Value);
            }

            AssertOldestFirst(allocation.Dues);
        }
    }

    private static void AssertOldestFirst(IReadOnlyList<DueStatus> dues)
    {
        foreach (DueStatus open in dues.Where(due => due.Remaining > Centavos.Zero))
        {
            Assert.DoesNotContain(dues, due => due.Due.DueDate > open.Due.DueDate && due.Paid > Centavos.Zero);
        }
    }

    private static DueItem Due(string id, int day, long centavos) => new(id, id, Day(day), new Centavos(centavos));

    private static CreditItem Credit(string id, long centavos) => new(id, new Centavos(centavos));
}
