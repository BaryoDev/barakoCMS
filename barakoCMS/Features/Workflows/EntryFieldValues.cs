using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using barakoCMS.Core.Validation;
using barakoCMS.Models;

namespace barakoCMS.Features.Workflows;

/// <summary>How the entry field wait compares the value of a field with the one a step names.</summary>
internal enum FieldComparison
{
    /// <summary>The text as stored, ordinal and case sensitive.</summary>
    Text,

    /// <summary>A uuid, parsed, so case and braces do not matter.</summary>
    Uuid,

    /// <summary>True or false, in any case.</summary>
    Bool,

    /// <summary>A number, parsed with the invariant culture, so 1 and 1.0 are one value.</summary>
    Number,

    /// <summary>The calendar date as written.</summary>
    Date,

    /// <summary>The instant, in UTC.</summary>
    DateTime,
}

/// <summary>
/// What the entry field wait reads off an entry: the value of a field, whether it equals a written
/// literal, and a fingerprint of it for the change form. One function for each, used by the check made
/// when the step opens and by the check made on every signal and at the deadline, so the two cannot
/// disagree about what a value is.
/// </summary>
internal static class EntryFieldValues
{
    /// <summary>The start of every fingerprint, so a later form of it can be told apart.</summary>
    public const string FingerprintPrefix = "v1:";

    private const string None = "none";

    /// <summary>
    /// How a field is compared against a written value, or null when it can only be waited on for a
    /// change: the value has no one written form (a time, a list, an object), or it is not one the
    /// author sets (a rollup).
    /// </summary>
    public static FieldComparison? ComparisonOf(FieldDefinition field)
    {
        if (field.Rollup is not null || field.Multiple)
        {
            return null;
        }

        return FieldTypeRegistry.CanonicalName(field.Type) switch
        {
            "string" or "text" or "email" or "url" or "slug" or "markdown" or "choice" => FieldComparison.Text,
            "uuid" => FieldComparison.Uuid,
            "bool" => FieldComparison.Bool,
            "int" or "decimal" or "money" => FieldComparison.Number,
            "date" => FieldComparison.Date,
            "datetime" => FieldComparison.DateTime,
            _ => null,
        };
    }

    /// <summary>The value an entry holds under a field name, matched as the data of an entry is read elsewhere. Null when it holds none.</summary>
    public static object? ValueOf(barakoCMS.Models.Content entry, string field)
    {
        if (entry.Data is not { } data)
        {
            return null;
        }

        if (data.TryGetValue(field, out var exact))
        {
            return exact;
        }

        foreach (var (key, value) in data)
        {
            if (string.Equals(key, field, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>The value in the one form two equal values share, or null when it is not one this comparison reads.</summary>
    public static string? Canonical(FieldComparison how, object? value)
    {
        if (value is null)
        {
            return null;
        }

        return how switch
        {
            FieldComparison.Text => TextOf(value),
            FieldComparison.Uuid => Guid.TryParse(TextOf(value), out var id) ? id.ToString("N") : null,
            FieldComparison.Bool => BoolOf(value),
            FieldComparison.Number => NumberOf(value),
            FieldComparison.Date => InstantOf(value) is { } at ? at.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            FieldComparison.DateTime => InstantOf(value) is { } moment
                ? moment.UtcTicks.ToString(CultureInfo.InvariantCulture)
                : null,
            _ => null,
        };
    }

    /// <summary>Whether the stored value equals the literal a step wrote, by the field's own type.</summary>
    public static bool Holds(FieldDefinition field, object? stored, string literal) =>
        ComparisonOf(field) is { } how
        && Canonical(how, literal) is { } wanted
        && string.Equals(Canonical(how, stored), wanted, StringComparison.Ordinal);

    /// <summary>
    /// A hash of the value, for the wait to compare with later without keeping the value. Absent and
    /// null are one value. A field with no written form is hashed over its canonical JSON, with object
    /// keys in order.
    /// </summary>
    public static string Fingerprint(FieldDefinition field, object? value)
    {
        var form = value is null
            ? None
            : ComparisonOf(field) is { } how && Canonical(how, value) is { } canonical
                ? "e:" + canonical
                : "j:" + CanonicalJson(value);

        return FingerprintPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(form)));
    }

    private static string? TextOf(object value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        JsonElement or System.Collections.IEnumerable => null,
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => null,
    };

    private static string? BoolOf(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        JsonElement { ValueKind: JsonValueKind.True } => "true",
        JsonElement { ValueKind: JsonValueKind.False } => "false",
        string text when bool.TryParse(text, out var parsed) => parsed ? "true" : "false",
        _ => null,
    };

    private static string? NumberOf(object value)
    {
        decimal? number = value switch
        {
            long or int or short or byte or sbyte or ushort or uint => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
            decimal exact => exact,
            double or float => TryDecimal(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            JsonElement { ValueKind: JsonValueKind.Number } element => element.TryGetDecimal(out var read) ? read : null,
            string text => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
            _ => null,
        };

        return number is { } found ? Normalize(found) : null;
    }

    private static decimal? TryDecimal(double value) =>
        double.IsFinite(value) && Math.Abs(value) < 7.9e27 ? (decimal)value : null;

    /// <summary>The number without trailing zeros, so 1 and 1.0 read the same.</summary>
    private static string Normalize(decimal number) =>
        number.ToString("0.############################", CultureInfo.InvariantCulture);

    private static DateTimeOffset? InstantOf(object value) => value switch
    {
        DateTimeOffset moment => moment,
        DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, time.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : time.Kind)),
        JsonElement { ValueKind: JsonValueKind.String } element => ParseInstant(element.GetString()),
        string text => ParseInstant(text),
        _ => null,
    };

    // The ISO 8601 forms a date or datetime field is written in, and nothing else. A lenient parse reads
    // "10:00" as today at ten and "12/11" by the culture, so the same literal would mean another instant
    // tomorrow or on another server. Text with no offset is read as UTC, so a value written the same way
    // twice is the same instant on any server.
    private static readonly string[] InstantFormats =
    [
        "yyyy-MM-dd",
        "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
    ];

    private static DateTimeOffset? ParseInstant(string? text) =>
        DateTimeOffset.TryParseExact(text, InstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment)
            ? moment
            : null;

    /// <summary>JSON with object keys in order and numbers without trailing zeros, so one value has one text.</summary>
    internal static string CanonicalJson(object? value)
    {
        var text = new StringBuilder();
        Write(text, value);
        return text.ToString();
    }

    private static void Write(StringBuilder text, object? value)
    {
        switch (value)
        {
            case null:
                text.Append("null");
                break;
            case string s:
                text.Append(JsonSerializer.Serialize(s));
                break;
            case bool flag:
                text.Append(flag ? "true" : "false");
                break;
            case DateTime or DateTimeOffset:
                text.Append(JsonSerializer.Serialize(((IFormattable)value).ToString("o", CultureInfo.InvariantCulture)));
                break;
            case JsonElement element:
                WriteElement(text, element);
                break;
            case IDictionary<string, object> map:
                WriteObject(text, map.Select(p => (p.Key, (object?)p.Value)));
                break;
            case System.Collections.IDictionary legacy:
                WriteObject(text, legacy.Keys.Cast<object>().Select(k => (Convert.ToString(k, CultureInfo.InvariantCulture) ?? string.Empty, legacy[k])));
                break;
            case System.Collections.IEnumerable list:
                text.Append('[');
                var first = true;
                foreach (var item in list)
                {
                    if (!first)
                    {
                        text.Append(',');
                    }

                    first = false;
                    Write(text, item);
                }

                text.Append(']');
                break;
            case long or int or short or byte or sbyte or ushort or uint or decimal:
                text.Append(Normalize(Convert.ToDecimal(value, CultureInfo.InvariantCulture)));
                break;
            case IFormattable other:
                text.Append(other.ToString(null, CultureInfo.InvariantCulture));
                break;
            default:
                text.Append(JsonSerializer.Serialize(value.ToString()));
                break;
        }
    }

    private static void WriteObject(StringBuilder text, IEnumerable<(string Key, object? Value)> members)
    {
        text.Append('{');
        var first = true;
        foreach (var (key, member) in members.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            if (!first)
            {
                text.Append(',');
            }

            first = false;
            text.Append(JsonSerializer.Serialize(key)).Append(':');
            Write(text, member);
        }

        text.Append('}');
    }

    private static void WriteElement(StringBuilder text, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(text, element.EnumerateObject().Select(p => (p.Name, (object?)p.Value)));
                break;
            case JsonValueKind.Array:
                Write(text, element.EnumerateArray().Select(e => (object?)e).ToList());
                break;
            case JsonValueKind.String:
                text.Append(JsonSerializer.Serialize(element.GetString()));
                break;
            case JsonValueKind.Number:
                text.Append(element.TryGetDecimal(out var number) ? Normalize(number) : element.GetRawText());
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
}
