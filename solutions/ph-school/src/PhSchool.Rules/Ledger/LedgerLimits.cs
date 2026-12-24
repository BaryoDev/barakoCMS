namespace PhSchool.Rules.Ledger;

internal static class LedgerLimits
{
    /// <summary>
    /// The most a list of amounts may add up to. A quarter of what a long holds, so a balance, a plan and
    /// the difference between them always fit too.
    /// </summary>
    public const long MostCentavos = long.MaxValue / 4;

    public static bool CanAddUp(IEnumerable<Centavos> amounts) => amounts.Sum(amount => Math.Abs((decimal)amount.Value)) <= MostCentavos;
}
