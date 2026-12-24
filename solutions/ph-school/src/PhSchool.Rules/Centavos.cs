using System.Globalization;

namespace PhSchool.Rules;

/// <summary>An amount of Philippine pesos as a whole number of centavos.</summary>
public readonly record struct Centavos(long Value) : IComparable<Centavos>
{
    public static readonly Centavos Zero = new(0);

    public decimal Pesos => Value / 100m;

    public bool IsNegative => Value < 0;

    /// <summary>Refuses an amount with more than two decimals instead of rounding it.</summary>
    public static Centavos FromPesos(decimal pesos)
    {
        decimal centavos = pesos * 100m;
        if (decimal.Truncate(centavos) != centavos)
        {
            throw new ArgumentException("An amount in pesos has at most two decimals.", nameof(pesos));
        }

        return new Centavos(decimal.ToInt64(centavos));
    }

    public static Centavos operator +(Centavos a, Centavos b) => new(checked(a.Value + b.Value));

    public static Centavos operator -(Centavos a, Centavos b) => new(checked(a.Value - b.Value));

    public static Centavos operator -(Centavos a) => new(checked(-a.Value));

    public static bool operator <(Centavos a, Centavos b) => a.Value < b.Value;

    public static bool operator >(Centavos a, Centavos b) => a.Value > b.Value;

    public static bool operator <=(Centavos a, Centavos b) => a.Value <= b.Value;

    public static bool operator >=(Centavos a, Centavos b) => a.Value >= b.Value;

    public int CompareTo(Centavos other) => Value.CompareTo(other.Value);

    public override string ToString() => Pesos.ToString("N2", CultureInfo.InvariantCulture);
}
