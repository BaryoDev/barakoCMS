using System.Globalization;
using System.Numerics;

namespace PhSchool.Rules.Grading;

/// <summary>
/// A fraction kept exactly. Three scores out of 30 items and two out of 7 can add up to exactly 74.5, and a
/// decimal that was cut after 28 digits would then round the wrong way.
/// </summary>
public readonly struct ExactNumber : IEquatable<ExactNumber>, IComparable<ExactNumber>
{
    private readonly BigInteger _bottomLessOne;

    private ExactNumber(BigInteger top, BigInteger bottom)
    {
        BigInteger shared = BigInteger.GreatestCommonDivisor(top, bottom);
        if (bottom.Sign < 0)
        {
            shared = -shared;
        }

        Top = top / shared;
        _bottomLessOne = (bottom / shared) - 1;
    }

    public BigInteger Top { get; }

    public BigInteger Bottom => _bottomLessOne + 1;

    public static ExactNumber From(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        BigInteger top = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        int places = (bits[3] >> 16) & 0xFF;
        return new ExactNumber(bits[3] < 0 ? -top : top, BigInteger.Pow(10, places));
    }

    public static implicit operator ExactNumber(int value) => new(value, 1);

    public static ExactNumber operator +(ExactNumber a, ExactNumber b) =>
        new((a.Top * b.Bottom) + (b.Top * a.Bottom), a.Bottom * b.Bottom);

    public static ExactNumber operator *(ExactNumber a, ExactNumber b) => new(a.Top * b.Top, a.Bottom * b.Bottom);

    public static ExactNumber operator /(ExactNumber a, ExactNumber b) =>
        b.Top.IsZero ? throw new DivideByZeroException() : new(a.Top * b.Bottom, a.Bottom * b.Top);

    public static bool operator <(ExactNumber a, ExactNumber b) => a.CompareTo(b) < 0;

    public static bool operator >(ExactNumber a, ExactNumber b) => a.CompareTo(b) > 0;

    public static bool operator <=(ExactNumber a, ExactNumber b) => a.CompareTo(b) <= 0;

    public static bool operator >=(ExactNumber a, ExactNumber b) => a.CompareTo(b) >= 0;

    public static bool operator ==(ExactNumber a, ExactNumber b) => a.Equals(b);

    public static bool operator !=(ExactNumber a, ExactNumber b) => !a.Equals(b);

    public static ExactNumber Sum(IEnumerable<ExactNumber> values) =>
        values.Aggregate((ExactNumber)0, (sum, value) => sum + value);

    /// <summary>Rounds a number that is not negative, which every score, percentage and grade is.</summary>
    public ExactNumber Round(int places, HalfRounding half)
    {
        if (Top.Sign < 0)
        {
            throw new InvalidOperationException("Only a number that is not negative is rounded here.");
        }

        BigInteger scale = BigInteger.Pow(10, places);
        BigInteger whole = BigInteger.DivRem(Top * scale, Bottom, out BigInteger rest);
        int against = (rest * 2).CompareTo(Bottom);
        bool up = against > 0 || (against == 0 && half switch
        {
            HalfRounding.Up => true,
            HalfRounding.Down => false,
            HalfRounding.ToEven => !whole.IsEven,
            _ => throw new ArgumentOutOfRangeException(nameof(half)),
        });
        return new ExactNumber(up ? whole + 1 : whole, scale);
    }

    public int RoundToWhole(HalfRounding half) => (int)Round(0, half).Top;

    /// <summary>For showing and for files. Nothing is worked out from it.</summary>
    public decimal ToDecimal(int places)
    {
        ExactNumber rounded = Round(places, HalfRounding.Up);
        return (decimal)rounded.Top / (decimal)rounded.Bottom;
    }

    public int CompareTo(ExactNumber other) => (Top * other.Bottom).CompareTo(other.Top * Bottom);

    public bool Equals(ExactNumber other) => Top == other.Top && Bottom == other.Bottom;

    public override bool Equals(object? obj) => obj is ExactNumber other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Top, _bottomLessOne);

    /// <summary><c>149/2</c>, or <c>75</c> for a whole number.</summary>
    public override string ToString() => Bottom.IsOne
        ? Top.ToString(CultureInfo.InvariantCulture)
        : string.Create(CultureInfo.InvariantCulture, $"{Top}/{Bottom}");
}
