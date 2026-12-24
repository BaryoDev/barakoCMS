using PhSchool.Rules.Model;

namespace PhSchool.Rules.Ledger;

public sealed record FeeLine(string Code, string Name, Centavos Amount);

/// <summary>The fees of one grade level for one school year.</summary>
public sealed record FeeSchedule(string Id, SchoolYear SchoolYear, GradeLevel GradeLevel, IReadOnlyList<FeeLine> Lines);

/// <summary>
/// A discount on the named fee lines. A percentage applies to each line on its own. A fixed amount is one
/// total, taken from the lines in the order they are named.
/// <para>
/// Percentages of the full amount are added up before rounding. When rounding alone would pass the fee, or
/// when they make up the whole fee, the last one takes what is left on the line. Two halves of 100.01 are
/// 50.01 and 50.00 under half up. Percentages that really add up to more than the fee are refused.
/// </para>
/// </summary>
public sealed record DiscountRule
{
    private DiscountRule(string code, string name, IReadOnlyList<string> lineCodes, decimal? percent, Centavos? fixedAmount)
    {
        Code = code;
        Name = name;
        LineCodes = lineCodes;
        Percent = percent;
        FixedAmount = fixedAmount;
    }

    public string Code { get; }

    public string Name { get; }

    public IReadOnlyList<string> LineCodes { get; }

    public decimal? Percent { get; }

    public Centavos? FixedAmount { get; }

    public static DiscountRule Percentage(string code, string name, decimal percent, params string[] lineCodes) =>
        new(code, name, lineCodes, percent, null);

    public static DiscountRule Fixed(string code, string name, Centavos amount, params string[] lineCodes) =>
        new(code, name, lineCodes, null, amount);
}

/// <summary>What a percentage is taken of when a line has more than one discount.</summary>
public enum PercentageBase
{
    FullAmount,
    AmountLeftAfterEarlierDiscounts,
}

/// <summary>Choices the school makes. There is no default, so nobody inherits a rule they did not pick.</summary>
public sealed record AssessmentPolicy(CentavoRounding Rounding, PercentageBase PercentageBase);
