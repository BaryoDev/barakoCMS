using System.Globalization;
using System.Text;

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>
/// The workbook format writes a character XML cannot hold as <c>_x0001_</c>, so text that already looks
/// like that has its first underscore written the same way.
/// </summary>
internal static class SpreadsheetText
{
    public const int MaxLength = 32_767;
    private const int SignificantDigits = 15;
    private const int MaxDecimals = 28;

    public static string Encode(string text)
    {
        string normal = text.Replace("\r\n", "\n").Replace('\r', '\n');
        StringBuilder? encoded = null;
        for (int i = 0; i < normal.Length; i++)
        {
            char c = normal[i];
            bool pair = char.IsHighSurrogate(c) && i + 1 < normal.Length && char.IsLowSurrogate(normal[i + 1]);
            bool escape = c == '_' ? IsEscape(normal, i) : !pair && !System.Xml.XmlConvert.IsXmlChar(c);
            if (escape)
            {
                encoded ??= new StringBuilder(normal, 0, i, normal.Length + 16);
                encoded.Append("_x").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)).Append('_');
                continue;
            }

            encoded?.Append(c);
            if (pair)
            {
                i++;
                encoded?.Append(normal[i]);
            }
        }

        return encoded?.ToString() ?? normal;
    }

    public static string Decode(string text)
    {
        if (!text.Contains("_x", StringComparison.Ordinal))
        {
            return text;
        }

        StringBuilder decoded = new(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (IsEscape(text, i))
            {
                decoded.Append((char)int.Parse(text.AsSpan(i + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                i += 6;
            }
            else
            {
                decoded.Append(text[i]);
            }
        }

        return decoded.ToString();
    }

    private static bool IsEscape(string text, int at) =>
        at + 6 < text.Length && text[at] == '_' && text[at + 1] == 'x' && text[at + 6] == '_'
        && char.IsAsciiHexDigit(text[at + 2]) && char.IsAsciiHexDigit(text[at + 3])
        && char.IsAsciiHexDigit(text[at + 4]) && char.IsAsciiHexDigit(text[at + 5]);

    /// <summary>
    /// A spreadsheet keeps 15 significant digits. Digits past that are rounded off after the point, where they
    /// are only the tail of a division. Before the point they mean something, so such a number becomes text.
    /// </summary>
    public static CellContent Storable(CellContent content)
    {
        if (content is not NumberContent { Value: decimal value })
        {
            return content;
        }

        string text = Number(Math.Abs(value));
        int point = text.IndexOf('.');
        int whole = point < 0 ? text.Length : point;
        if (whole > SignificantDigits)
        {
            return text.Replace(".", "").Trim('0').Length <= SignificantDigits ? content : CellContent.Text(Number(value));
        }

        int zeros = value is > -1 and < 1 ? text.Skip(2).TakeWhile(digit => digit == '0').Count() + 1 : 0;
        int places = Math.Min(MaxDecimals, SignificantDigits - whole + zeros);
        return CellContent.Number(Math.Round(value, places, MidpointRounding.AwayFromZero));
    }

    public static string Number(decimal value) =>
        value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>Cut to what a cell holds, without splitting a character in two.</summary>
    public static string Cut(string text) =>
        text.Length <= MaxLength ? text : text[..(char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength)];

    public static void CheckLength(string text, string at)
    {
        if (text.Length > MaxLength)
        {
            throw new WorkbookException($"The text for {at} is longer than the {MaxLength} characters a cell holds.");
        }
    }
}
