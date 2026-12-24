namespace PhSchool.Rules.Ledger;

/// <summary>What the school does with a fraction of a centavo. School policy, so it is always passed in.</summary>
public enum CentavoRounding
{
    HalfUp,
    HalfToEven,
    Down,
    Up,
}

public static class Percentages
{
    /// <summary>A percentage of an amount that is not negative, rounded once to a whole centavo.</summary>
    public static Centavos Of(Centavos amount, decimal percent, CentavoRounding rounding)
    {
        if (amount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "The amount cannot be negative.");
        }

        if (percent < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(percent), "The percentage cannot be negative.");
        }

        decimal exact = ExactOf(amount, percent);
        decimal rounded = rounding switch
        {
            CentavoRounding.HalfUp => decimal.Round(exact, 0, MidpointRounding.AwayFromZero),
            CentavoRounding.HalfToEven => decimal.Round(exact, 0, MidpointRounding.ToEven),
            CentavoRounding.Down => decimal.Floor(exact),
            CentavoRounding.Up => decimal.Ceiling(exact),
            _ => throw new ArgumentOutOfRangeException(nameof(rounding)),
        };
        return new Centavos(decimal.ToInt64(rounded));
    }

    internal static decimal ExactOf(Centavos amount, decimal percent) => amount.Value * percent / 100m;
}
