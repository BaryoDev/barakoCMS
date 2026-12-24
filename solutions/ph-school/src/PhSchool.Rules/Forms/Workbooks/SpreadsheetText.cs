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
    /// A spreadsheet keeps 15 significant digits and changes the rest without a word, so a longer number is refused.
    /// </summary>
    public static string Number(decimal value, string at)
    {
        string text = value.ToString("0.############################", CultureInfo.InvariantCulture);
        string digits = text.Replace("-", "").Replace(".", "").Trim('0');
        return digits.Length <= 15
            ? text
            : throw new WorkbookException($"The number for {at} has more than 15 digits. Bind it as text.");
    }

    public static void CheckLength(string text, string at)
    {
        if (text.Length > MaxLength)
        {
            throw new WorkbookException($"The text for {at} is longer than the {MaxLength} characters a cell holds.");
        }
    }
}
