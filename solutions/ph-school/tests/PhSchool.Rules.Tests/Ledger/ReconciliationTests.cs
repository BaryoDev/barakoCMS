using FluentAssertions;
using PhSchool.Rules.Ledger;
using Xunit;
using static PhSchool.Rules.Tests.Ledger.LedgerSamples;

namespace PhSchool.Rules.Tests.Ledger;

public class ReconciliationTests
{
    [Fact]
    public void Each_kind_of_difference_lands_in_its_own_list()
    {
        LedgerEntry voided = Entry("p6", LedgerEntryKind.Payment, 60, reference: "OR-6");
        LedgerEntry[] ledger =
        [
            Entry("c1", LedgerEntryKind.Charge, 999, reference: "OR-1"),
            Entry("p1", LedgerEntryKind.Payment, 10, reference: "OR-1"),
            Entry("p2", LedgerEntryKind.Payment, 20, reference: "OR-2"),
            Entry("p3", LedgerEntryKind.Payment, 30, reference: "OR-3"),
            Entry("p4a", LedgerEntryKind.Payment, 40, reference: "OR-4"),
            Entry("p4b", LedgerEntryKind.Payment, 40, reference: "OR-4"),
            Entry("p7", LedgerEntryKind.Payment, 70, reference: "OR-7"),
            voided,
            VoidOf(voided, "v1", 2),
        ];
        Collection[] cash =
        [
            Cash(" or-1 ", 10), Cash("OR-3", 31), Cash("OR-4", 40), Cash("OR-5", 50), Cash("OR-5", 50), Cash("OR-6", 60), Cash("OR-7", 70, day: 2),
            Cash(null, 5),
        ];

        ReconciliationReport report = Reconciliation.Compare(ledger, cash).Value!;

        Names(report.MissingFromCollections).Should().Equal("OR-2");
        Names(report.MissingFromLedger).Should().Equal("OR-5", "OR-6", "");
        Names(report.DuplicatesInLedger).Should().Equal("OR-4");
        Names(report.DuplicatesInCollections).Should().Equal("OR-5");
        report.AmountDifferences.Select(item => (item.Reference, item.Difference.Value)).Should().Equal(("OR-3", -1), ("OR-4", 40));
        Names(report.DateDifferences).Should().Equal("OR-7");
        report.Difference.Value.Should().Be(210 - 316);
        report.Agrees.Should().BeFalse();
    }

    [Fact]
    public void One_remittance_for_many_learners_agrees_on_its_total()
    {
        LedgerEntry[] ledger =
        [
            Entry("p1", LedgerEntryKind.Payment, 100, subsidy: "ESC", reference: "R-1"),
            Entry("p2", LedgerEntryKind.Payment, 250, learner: "learner-b", subsidy: "ESC", reference: "R-1"),
        ];

        ReconciliationReport report = Reconciliation.Compare(ledger, [Cash("R-1", 350)]).Value!;

        report.Difference.Should().Be(Centavos.Zero);
        report.AmountDifferences.Should().BeEmpty();
        Names(report.DuplicatesInLedger).Should().Equal("R-1");
    }

    [Fact]
    public void A_broken_ledger_is_not_reconciled()
    {
        LedgerEntry stray = VoidOf(Entry("gone", LedgerEntryKind.Payment, 5), "v1", 2);

        Reconciliation.Compare([stray], []).Value.Should().BeNull();
    }

    private static IEnumerable<string> Names(IEnumerable<ReferenceComparison> items) => items.Select(item => item.Reference);

    private static Collection Cash(string? reference, long centavos, int day = 1) => new(reference, Day(day), new Centavos(centavos));
}
