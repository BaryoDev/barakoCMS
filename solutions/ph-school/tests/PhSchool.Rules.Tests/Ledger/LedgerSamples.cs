using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Rules.Tests.Ledger;

internal static class LedgerSamples
{
    public static readonly SchoolYear Year = new(2027);

    public static LedgerEntry Entry(
        string id,
        LedgerEntryKind kind,
        long centavos,
        int day = 1,
        string learner = "learner-a",
        string? subsidy = null,
        string? reference = null) =>
        new(id, learner, Year, Day(day), reference ?? $"ref-{id}", kind, new Centavos(centavos), $"line {id}") { SubsidyCode = subsidy };

    public static LedgerEntry VoidOf(LedgerEntry target, string id, int day) =>
        LedgerEntry.VoidOf(target, id, Day(day), $"ref-{id}", "Typed twice");

    /// <summary>Day 1 is 1 June 2027.</summary>
    public static DateOnly Day(int day) => new DateOnly(2027, 5, 31).AddDays(day);

    /// <summary>A valid ledger in posting order: five learners, two years, voids, refunds and two programs.</summary>
    public static List<LedgerEntry> RandomLedger(Random random)
    {
        LedgerEntryKind[] kinds =
        [
            LedgerEntryKind.Charge, LedgerEntryKind.Charge, LedgerEntryKind.Discount, LedgerEntryKind.SubsidyCredit,
            LedgerEntryKind.Payment, LedgerEntryKind.Payment, LedgerEntryKind.Refund,
        ];
        var entries = new List<LedgerEntry>();
        var open = new List<LedgerEntry>();
        int count = random.Next(0, 40);
        for (int i = 0; i < count; i++)
        {
            if (open.Count > 0 && random.Next(5) == 0)
            {
                LedgerEntry target = open[random.Next(open.Count)];
                open.Remove(target);
                entries.Add(LedgerEntry.VoidOf(target, $"e{i}", target.Date.AddDays(random.Next(0, 60)), $"r{i}", "Wrong account"));
                continue;
            }

            LedgerEntryKind kind = kinds[random.Next(kinds.Length)];
            bool canBeSubsidy = kind is LedgerEntryKind.Payment or LedgerEntryKind.Refund;
            string? subsidy = kind == LedgerEntryKind.SubsidyCredit || (canBeSubsidy && random.Next(3) == 0)
                ? (random.Next(2) == 0 ? "ESC" : "VOUCHER")
                : null;
            var entry = new LedgerEntry(
                $"e{i}",
                $"learner-{random.Next(5)}",
                new SchoolYear(random.Next(4) == 0 ? 2026 : 2027),
                Day(random.Next(1, 300)),
                $"r{i}",
                kind,
                new Centavos(random.NextInt64(1, 5_000_000)),
                "Sample line")
            { SubsidyCode = subsidy };
            entries.Add(entry);
            open.Add(entry);
        }

        return entries;
    }
}
