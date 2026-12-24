namespace PhSchool.Rules.Grading;

public sealed record TransmutationRow(decimal LowestInitialGrade, int Grade);

/// <summary>Turns an initial grade at two decimals into a term grade. Rows go from the highest down to 0.</summary>
public sealed record TransmutationTable(IReadOnlyList<TransmutationRow> Rows)
{
    /// <summary>School year 2026-2027 only. The rows below 75 follow no formula.</summary>
    public static TransmutationTable For2026 { get; } = new(
    [
        new(99.50m, 100), new(98.32m, 99), new(97.14m, 98), new(95.96m, 97), new(94.78m, 96), new(93.60m, 95),
        new(92.42m, 94), new(91.24m, 93), new(90.06m, 92), new(88.88m, 91), new(87.70m, 90), new(86.52m, 89),
        new(85.34m, 88), new(84.16m, 87), new(82.98m, 86), new(81.80m, 85), new(80.62m, 84), new(79.44m, 83),
        new(78.26m, 82), new(77.08m, 81), new(75.90m, 80), new(74.72m, 79), new(73.54m, 78), new(72.36m, 77),
        new(71.18m, 76), new(70.00m, 75), new(65.34m, 74), new(60.67m, 73), new(56.01m, 72), new(51.34m, 71),
        new(46.67m, 70), new(42.01m, 69), new(37.34m, 68), new(32.68m, 67), new(28.01m, 66), new(23.35m, 65),
        new(18.68m, 64), new(14.01m, 63), new(9.35m, 62), new(4.68m, 61), new(0.00m, 60),
    ]);

    public int GradeFor(ExactNumber initialGrade, HalfRounding half)
    {
        decimal lookedUp = initialGrade.Round(2, half).ToDecimal(2);
        return Rows.First(row => lookedUp >= row.LowestInitialGrade).Grade;
    }
}
