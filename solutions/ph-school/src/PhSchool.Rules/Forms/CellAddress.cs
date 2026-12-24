using System.Globalization;

namespace PhSchool.Rules.Forms;

/// <summary>One cell, both parts counted from 1: B7 is column 2, row 7.</summary>
public readonly record struct CellAddress : IComparable<CellAddress>
{
    public const int MaxColumn = 16_384;
    public const int MaxRow = 1_048_576;

    public CellAddress(int column, int row)
    {
        if (column is < 1 or > MaxColumn)
        {
            throw new ArgumentOutOfRangeException(nameof(column), "A column is 1 to 16384.");
        }

        if (row is < 1 or > MaxRow)
        {
            throw new ArgumentOutOfRangeException(nameof(row), "A row is 1 to 1048576.");
        }

        Column = column;
        Row = row;
    }

    public int Column { get; }

    public int Row { get; }

    public static CellAddress Parse(string text) =>
        TryParse(text, out CellAddress address)
            ? address
            : throw new FormatException($"'{text}' is not a cell address.");

    /// <summary>Accepts B7 and the absolute forms $B$7, $B7 and B$7.</summary>
    public static bool TryParse(string? text, out CellAddress address)
    {
        address = default;
        ReadOnlySpan<char> rest = text.AsSpan();
        if (rest.StartsWith("$"))
        {
            rest = rest[1..];
        }

        int letters = 0;
        while (letters < rest.Length && char.IsAsciiLetter(rest[letters]))
        {
            letters++;
        }

        if (!TryParseColumn(rest[..letters], out int column))
        {
            return false;
        }

        rest = rest[letters..];
        if (rest.StartsWith("$"))
        {
            rest = rest[1..];
        }

        if (!int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int row) || row is < 1 or > MaxRow)
        {
            return false;
        }

        address = new CellAddress(column, row);
        return true;
    }

    public static bool TryParseColumn(ReadOnlySpan<char> letters, out int column)
    {
        column = 0;
        if (letters.Length is 0 or > 3)
        {
            return false;
        }

        foreach (char letter in letters)
        {
            if (!char.IsAsciiLetter(letter))
            {
                return false;
            }

            column = (column * 26) + (char.ToUpperInvariant(letter) - 'A' + 1);
        }

        return column <= MaxColumn;
    }

    public static string ColumnName(int column)
    {
        string name = "";
        for (int rest = column; rest > 0; rest = (rest - 1) / 26)
        {
            name = (char)('A' + ((rest - 1) % 26)) + name;
        }

        return name;
    }

    public CellAddress Offset(int columns, int rows) => new(Column + columns, Row + rows);

    /// <summary>Row first, then column, the order cells are stored in a sheet.</summary>
    public int CompareTo(CellAddress other) =>
        Row != other.Row ? Row.CompareTo(other.Row) : Column.CompareTo(other.Column);

    public override string ToString() => ColumnName(Column) + Row.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A block of cells, both corners included.</summary>
public readonly record struct CellRange
{
    public CellRange(CellAddress a, CellAddress b)
    {
        From = new CellAddress(Math.Min(a.Column, b.Column), Math.Min(a.Row, b.Row));
        To = new CellAddress(Math.Max(a.Column, b.Column), Math.Max(a.Row, b.Row));
    }

    public CellAddress From { get; }

    public CellAddress To { get; }

    public int Columns => To.Column - From.Column + 1;

    public int Rows => To.Row - From.Row + 1;

    public bool IsSingleCell => From == To;

    public static CellRange Parse(string text) =>
        TryParse(text, out CellRange range) ? range : throw new FormatException($"'{text}' is not a cell range.");

    /// <summary>Accepts A1:F1, and A1 alone as a range of one cell.</summary>
    public static bool TryParse(string? text, out CellRange range)
    {
        range = default;
        string[] corners = (text ?? "").Split(':');
        if (corners.Length > 2
            || !CellAddress.TryParse(corners[0], out CellAddress from)
            || !CellAddress.TryParse(corners[^1], out CellAddress to))
        {
            return false;
        }

        range = new CellRange(from, to);
        return true;
    }

    public bool Contains(CellAddress cell) =>
        cell.Column >= From.Column && cell.Column <= To.Column && cell.Row >= From.Row && cell.Row <= To.Row;

    public bool Intersects(CellRange other) =>
        From.Column <= other.To.Column && other.From.Column <= To.Column
        && From.Row <= other.To.Row && other.From.Row <= To.Row;

    public IEnumerable<CellAddress> Cells()
    {
        for (int row = From.Row; row <= To.Row; row++)
        {
            for (int column = From.Column; column <= To.Column; column++)
            {
                yield return new CellAddress(column, row);
            }
        }
    }

    public override string ToString() => IsSingleCell ? From.ToString() : $"{From}:{To}";
}
