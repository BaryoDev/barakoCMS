using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Rules.Tests.Ledger.LedgerSamples;

namespace PhSchool.Rules.Tests.Ledger;

/// <summary>Thousands of random ledgers against sums written here from the rule itself, on plain numbers.</summary>
public class LedgerPropertyTests
{
    [Fact]
    public void Every_statement_equals_an_independent_sum_of_the_entries()
    {
        var random = new Random(20270603);
        int notEmpty = 0, withVoid = 0, withSubsidy = 0, withRestored = 0;
        for (int run = 0; run < 20_000; run++)
        {
            List<LedgerEntry> ledger = RandomLedger(random);
            DateOnly asOf = Day(random.Next(1, 361));
            string learner = $"learner-{random.Next(5)}";
            InstalmentPlan? plan = random.Next(2) == 0 ? null : RandomPlan(random);

            RestoredSubsidyPolicy? restored = random.Next(2) == 0 ? null : RestoredSubsidyPolicy.DaysAfter(random.Next(0, 90));

            StatementOfAccount statement = Statements.Build(ledger, learner, Year, asOf, plan, restored).Value!;

            (long family, long subsidy) = NaiveSum(ledger, learner, asOf, 2027);
            (long oldFamily, long oldSubsidy) = NaiveSum(ledger, learner, asOf, 2026);
            Assert.Equal((family, subsidy), (statement.Closing.Family.Value, statement.Closing.Subsidy.Value));
            Assert.Equal((oldFamily, oldSubsidy), (statement.EarlierYears.Family.Value, statement.EarlierYears.Subsidy.Value));
            Assert.Equal((family, subsidy), (statement.Totals.FamilyOwes.Value, statement.Totals.SubsidyOwes.Value));
            Assert.Equal(subsidy, statement.Subsidies.Sum(program => program.Owes.Value));
            long undecided = statement.DueDateNotDecided?.Remaining.Value ?? 0;
            Assert.Equal(family, statement.Dues.Sum(due => due.Remaining.Value) + undecided - statement.FamilyCredit.Value);
            Assert.True(undecided == 0 || (restored is null && statement.FamilyCredit == Centavos.Zero));
            Assert.Equal(
                statement.Dues.Sum(due => due.Remaining.Value),
                statement.Overdue.Value + statement.Dues.Where(due => due.Due.DueDate >= asOf).Sum(due => due.Remaining.Value));
            AssertRunningBalance(statement);

            notEmpty += statement.Lines.Count > 0 ? 1 : 0;
            withVoid += statement.Lines.Any(line => line.IsVoided) ? 1 : 0;
            withSubsidy += subsidy != 0 ? 1 : 0;
            withRestored += undecided != 0 ? 1 : 0;
        }

        Assert.True(notEmpty > 10_000 && withVoid > 3_000 && withSubsidy > 3_000 && withRestored > 50, $"The samples are too thin: {notEmpty}, {withVoid}, {withSubsidy}, {withRestored}.");
    }

    [Fact]
    public void Withdrawing_a_subsidy_never_makes_more_overdue_until_the_school_sets_a_date()
    {
        var random = new Random(20270606);
        int restoredSomething = 0, wasOverdue = 0;
        for (int run = 0; run < 10_000; run++)
        {
            LedgerEntry subsidy = Entry("sub", LedgerEntryKind.SubsidyCredit, random.NextInt64(1, 5_000_000), random.Next(1, 100), "learner-0", "ESC");
            LedgerEntry[] before = [.. RandomLedger(random).Where(entry => entry.Date <= Day(100)), subsidy];
            before = [.. before.Where(entry => entry.VoidsEntryId is null || before.Any(other => other.Id == entry.VoidsEntryId))];
            LedgerEntry[] after = [.. before, VoidOf(subsidy, "out", 101)];
            InstalmentPlan? plan = random.Next(2) == 0 ? null : RandomPlan(random);
            DateOnly asOf = Day(random.Next(101, 361));

            StatementOfAccount with = Statements.Build(before, "learner-0", Year, asOf, plan).Value!;
            StatementOfAccount without = Statements.Build(after, "learner-0", Year, asOf, plan).Value!;

            Assert.True(without.Overdue <= with.Overdue, $"Run {run}: {with.Overdue} became {without.Overdue}.");
            Assert.Equal(with.Closing.Family + subsidy.Amount, without.Closing.Family);
            restoredSomething += without.DueDateNotDecided is null ? 0 : 1;
            wasOverdue += with.Overdue > Centavos.Zero ? 1 : 0;
        }

        Assert.True(restoredSomething > 1_000 && wasOverdue > 500, $"The samples are too thin: {restoredSomething}, {wasOverdue}.");
    }

    [Fact]
    public void The_accounts_of_all_learners_sum_to_the_whole_ledger()
    {
        var random = new Random(20270604);
        for (int run = 0; run < 2_000; run++)
        {
            List<LedgerEntry> ledger = [.. RandomLedger(random).Select(entry => entry with { SchoolYear = Year })];
            long whole = 0;
            foreach (LedgerEntry entry in ledger)
            {
                whole += CashEffect(entry.Kind == LedgerEntryKind.Void ? ledger.Single(other => other.Id == entry.VoidsEntryId) : entry)
                    * (entry.Kind == LedgerEntryKind.Void ? -1 : 1);
            }

            long accounts = Enumerable.Range(0, 5)
                .Sum(i => Statements.Build(ledger, $"learner-{i}", Year, Day(1_000)).Value!.Closing.Total.Value);

            Assert.Equal(whole, accounts);
        }
    }

    [Fact]
    public void A_reconciliation_accounts_for_every_centavo_of_the_difference()
    {
        var random = new Random(20270605);
        int agreed = 0, differed = 0;
        for (int run = 0; run < 3_000; run++)
        {
            List<LedgerEntry> ledger = RandomLedger(random);
            bool tamper = random.Next(4) != 0;
            List<Collection> cash = CashFor(ledger, random, tamper);

            ReconciliationReport report = Reconciliation.Compare(ledger, cash).Value!;

            Assert.Equal(LivePayments(ledger).Sum(entry => entry.Amount.Value), report.LedgerTotal.Value);
            Assert.Equal(cash.Sum(line => line.Amount.Value), report.CollectionTotal.Value);
            long explained = report.MissingFromCollections.Sum(item => item.LedgerTotal.Value)
                - report.MissingFromLedger.Sum(item => item.CollectionTotal.Value)
                + report.AmountDifferences.Sum(item => item.Difference.Value);
            Assert.Equal(report.Difference.Value, explained);
            Assert.True(tamper || report.Agrees);
            agreed += report.Agrees ? 1 : 0;
            differed += report.Difference != Centavos.Zero ? 1 : 0;
        }

        Assert.True(agreed > 500 && differed > 500, $"The samples are too thin: {agreed}, {differed}.");
    }

    private static List<Collection> CashFor(List<LedgerEntry> ledger, Random random, bool tamper)
    {
        var cash = new List<Collection>();
        foreach (LedgerEntry payment in LivePayments(ledger))
        {
            var line = new Collection(payment.Reference, payment.Date, payment.Amount);
            switch (tamper ? random.Next(8) : 7)
            {
                case 0:
                    break;
                case 1:
                    cash.Add(line with { Amount = line.Amount + new Centavos(1) });
                    break;
                case 2:
                    cash.AddRange([line, line]);
                    break;
                case 3:
                    cash.AddRange([line, line with { Reference = $"x{cash.Count}" }, line with { Reference = null }]);
                    break;
                default:
                    cash.Add(line);
                    break;
            }
        }

        return cash;
    }

    private static List<LedgerEntry> LivePayments(List<LedgerEntry> ledger) =>
        [.. ledger.Where(entry => entry.Kind == LedgerEntryKind.Payment && !ledger.Exists(other => other.VoidsEntryId == entry.Id))];

    private static (long Family, long Subsidy) NaiveSum(List<LedgerEntry> ledger, string learner, DateOnly asOf, int year)
    {
        long family = 0, subsidy = 0;
        foreach (LedgerEntry entry in ledger)
        {
            if (entry.LearnerId != learner || entry.Date > asOf || entry.SchoolYear.StartYear != year)
            {
                continue;
            }

            LedgerEntry source = entry;
            long amount = entry.Amount.Value;
            if (entry.Kind == LedgerEntryKind.Void)
            {
                source = ledger.Single(other => other.Id == entry.VoidsEntryId);
                amount = -amount;
            }

            (long toFamily, long toSubsidy) = (source.Kind, source.SubsidyCode == null) switch
            {
                (LedgerEntryKind.Charge, _) => (amount, 0L),
                (LedgerEntryKind.Discount, _) => (-amount, 0L),
                (LedgerEntryKind.SubsidyCredit, _) => (-amount, amount),
                (LedgerEntryKind.Payment, true) => (-amount, 0L),
                (LedgerEntryKind.Payment, false) => (0L, -amount),
                (LedgerEntryKind.Refund, true) => (amount, 0L),
                (LedgerEntryKind.Refund, false) => (0L, amount),
                _ => throw new InvalidOperationException("The sample has a kind this sum does not know."),
            };
            family += toFamily;
            subsidy += toSubsidy;
        }

        return (family, subsidy);
    }

    /// <summary>What the entry does to the money owed to the school by anyone. A subsidy credit only changes who owes it.</summary>
    private static long CashEffect(LedgerEntry entry) => entry.Kind switch
    {
        LedgerEntryKind.Charge or LedgerEntryKind.Refund => entry.Amount.Value,
        LedgerEntryKind.Discount or LedgerEntryKind.Payment => -entry.Amount.Value,
        _ => 0,
    };

    private static void AssertRunningBalance(StatementOfAccount statement)
    {
        long running = 0;
        foreach (StatementLine line in statement.Lines)
        {
            running += line.Effect.Family.Value;
            Assert.Equal(running, line.Balance.Family.Value);
        }

        Assert.Equal(running, statement.Closing.Family.Value);
    }

    private static InstalmentPlan RandomPlan(Random random) => InstalmentPlan.Split(
        new Centavos(random.NextInt64(0, 10_000_000)),
        [.. Enumerable.Range(1, random.Next(1, 11)).Select(i => Day(i * 30))],
        RemainderPlacement.FirstInstalments);
}
