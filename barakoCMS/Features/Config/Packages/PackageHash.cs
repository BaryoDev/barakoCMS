using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// The hash of a solution package, written the way the <c>barako</c> command line writes the hash of a
/// document: SHA-256, in lowercase hex, of the document as compact JSON with every object's keys in
/// order.
/// </summary>
/// <remarks>
/// <para>
/// The command line hashes <c>JSON.stringify</c> of the document with its keys sorted, so the same
/// bytes have to come out here or a plan's hash never equals the install's. Where JavaScript has a
/// rule, this follows it and not .NET's: keys sort by UTF-16 code unit, except that a key which is a
/// whole number below 2^32 - 1 comes first, in numeric order, because that is the order JavaScript
/// keeps object keys in; a string escapes only the quote, the backslash and the control characters
/// and writes every other character as it is; a number is its double, written the shortest way that
/// reads back, in the form <c>Number.prototype.toString</c> uses; a key written twice keeps its
/// last value.
/// </para>
/// </remarks>
internal static class PackageHash
{
    /// <summary>The SHA-256 of <paramref name="canonical"/> in UTF-8, as 64 lowercase hex characters.</summary>
    public static string Of(string canonical) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

    /// <summary>The document as canonical JSON, or false when it holds text that is not valid Unicode.</summary>
    public static bool TryCanonical(JsonElement document, out string canonical)
    {
        var text = new StringBuilder();
        try
        {
            Write(document, text);
        }
        catch (InvalidOperationException)
        {
            // A string with a lone surrogate escape cannot be read as text.
            canonical = string.Empty;
            return false;
        }

        canonical = text.ToString();
        return true;
    }

    private static void Write(JsonElement element, StringBuilder text)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(element, text);
                break;
            case JsonValueKind.Array:
                text.Append('[');
                var first = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!first)
                    {
                        text.Append(',');
                    }

                    first = false;
                    Write(item, text);
                }

                text.Append(']');
                break;
            case JsonValueKind.String:
                WriteString(element.GetString()!, text);
                break;
            case JsonValueKind.Number:
                text.Append(Number(double.Parse(element.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture)));
                break;
            case JsonValueKind.True:
                text.Append("true");
                break;
            case JsonValueKind.False:
                text.Append("false");
                break;
            default:
                text.Append("null");
                break;
        }
    }

    private static void WriteObject(JsonElement element, StringBuilder text)
    {
        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            members[property.Name] = property.Value;
        }

        var keys = members.Keys.Where(IsArrayIndex).OrderBy(k => uint.Parse(k, CultureInfo.InvariantCulture))
            .Concat(members.Keys.Where(k => !IsArrayIndex(k)).Order(StringComparer.Ordinal));

        text.Append('{');
        var first = true;
        foreach (var key in keys)
        {
            if (!first)
            {
                text.Append(',');
            }

            first = false;
            WriteString(key, text);
            text.Append(':');
            Write(members[key], text);
        }

        text.Append('}');
    }

    /// <summary>A key JavaScript treats as an array index: a whole number from 0 to 2^32 - 2 with no leading zero.</summary>
    private static bool IsArrayIndex(string key) =>
        key.Length is > 0 and <= 10
        && key.All(c => c is >= '0' and <= '9')
        && (key == "0" || key[0] != '0')
        && ulong.Parse(key, CultureInfo.InvariantCulture) < uint.MaxValue;

    private static void WriteString(string value, StringBuilder text)
    {
        text.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': text.Append("\\\""); break;
                case '\\': text.Append("\\\\"); break;
                case '\b': text.Append("\\b"); break;
                case '\f': text.Append("\\f"); break;
                case '\n': text.Append("\\n"); break;
                case '\r': text.Append("\\r"); break;
                case '\t': text.Append("\\t"); break;
                case < ' ': text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: text.Append(c); break;
            }
        }

        text.Append('"');
    }

    /// <summary>A number as <c>JSON.stringify</c> writes it: <c>null</c> for one too large to be a double, <c>0</c> for either zero.</summary>
    internal static string Number(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return "null";
        }

        if (value == 0)
        {
            return "0";
        }

        // .NET writes the shortest text that reads back, in its own layout (1E+21, 1.5E-07). Take the
        // digits and where the point falls from it, and lay them out the way ECMAScript does.
        var written = Math.Abs(value).ToString(CultureInfo.InvariantCulture);
        var exponent = 0;
        if (written.IndexOf('E', StringComparison.Ordinal) is var e and >= 0)
        {
            exponent = int.Parse(written[(e + 1)..], CultureInfo.InvariantCulture);
            written = written[..e];
        }

        var dot = written.IndexOf('.', StringComparison.Ordinal);
        var digits = written.Replace(".", string.Empty, StringComparison.Ordinal);
        var n = (dot < 0 ? written.Length : dot) + exponent;
        var leading = digits.Length - digits.TrimStart('0').Length;
        digits = digits.Trim('0');
        n -= leading;
        var k = digits.Length;

        var sign = value < 0 ? "-" : string.Empty;
        if (k <= n && n <= 21)
        {
            return sign + digits + new string('0', n - k);
        }

        if (0 < n && n <= 21)
        {
            return sign + digits[..n] + "." + digits[n..];
        }

        if (-6 < n && n <= 0)
        {
            return sign + "0." + new string('0', -n) + digits;
        }

        var power = n - 1;
        var mantissa = k == 1 ? digits : digits[..1] + "." + digits[1..];
        return sign + mantissa + "e" + (power < 0 ? "-" : "+") + Math.Abs(power).ToString(CultureInfo.InvariantCulture);
    }
}
