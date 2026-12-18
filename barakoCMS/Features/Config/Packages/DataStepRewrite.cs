using System.Text.Json;
using barakoCMS.Core.Validation;
using barakoCMS.Models;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// What one data step does to the data of one entry. Each answers the data the entry should hold, or
/// null when the entry needs nothing, so running a step again over what it wrote finds nothing to do.
/// Field names are matched ignoring case, as every reader of an entry matches them.
/// </summary>
internal static class DataStepRewrite
{
    /// <summary>
    /// The data with the value under <paramref name="from"/> moved to <paramref name="to"/> and the old key dropped.
    /// A value already under <paramref name="to"/> stays, and the old one is dropped.
    /// </summary>
    public static Dictionary<string, object>? Rename(IReadOnlyDictionary<string, object> data, string from, string to)
    {
        var oldKey = KeyOf(data, from);
        if (oldKey is null || IsNothing(data[oldKey]))
        {
            return null;
        }

        var rewritten = new Dictionary<string, object>(data);
        var newKey = KeyOf(rewritten, to);
        if (newKey is null || IsNothing(rewritten[newKey]))
        {
            rewritten[newKey ?? to] = rewritten[oldKey];
        }

        rewritten.Remove(oldKey);
        return rewritten;
    }

    /// <summary>The data with <paramref name="value"/> under <paramref name="field"/>, or null when the entry already holds a value there.</summary>
    public static Dictionary<string, object>? SetDefault(IReadOnlyDictionary<string, object> data, string field, object value)
    {
        var key = KeyOf(data, field);
        if (key is not null && !IsNothing(data[key]))
        {
            return null;
        }

        return new Dictionary<string, object>(data) { [key ?? field] = value };
    }

    /// <summary>
    /// The data with the text under <paramref name="source"/> cut at the first <paramref name="separator"/> (a literal, never a
    /// pattern), the part before it written to <paramref name="first"/>, the rest to <paramref name="second"/>, and the old key
    /// dropped. A text with no separator goes whole to <paramref name="first"/>. A side that is empty is not written, and a
    /// target that already holds a value keeps it. An entry whose value is not a non-empty text is left alone.
    /// </summary>
    public static Dictionary<string, object>? Split(IReadOnlyDictionary<string, object> data, string source, string first, string second, string separator)
    {
        var oldKey = KeyOf(data, source);
        if (oldKey is null || TextOf(data[oldKey]) is not { Length: > 0 } text)
        {
            return null;
        }

        var at = text.IndexOf(separator, StringComparison.Ordinal);
        var rewritten = new Dictionary<string, object>(data);
        rewritten.Remove(oldKey);
        Keep(rewritten, first, at < 0 ? text : text[..at]);
        Keep(rewritten, second, at < 0 ? string.Empty : text[(at + separator.Length)..]);
        return rewritten;
    }

    /// <summary>Writes <paramref name="value"/> under <paramref name="field"/> unless it is empty or the field already holds a value.</summary>
    private static void Keep(Dictionary<string, object> data, string field, string value)
    {
        var key = KeyOf(data, field);
        if (value.Length > 0 && (key is null || IsNothing(data[key])))
        {
            data[key ?? field] = value;
        }
    }

    /// <summary>
    /// The data with the value under <paramref name="field"/> read as text, looked up in the mapping of
    /// <paramref name="change"/>, and written as a value of the type the change names. Lost is true when the value does not
    /// become one, which a field change drops and a data step refuses. Null data means the entry needs nothing.
    /// </summary>
    public static (Dictionary<string, object>? Data, bool Lost) Convert(IReadOnlyDictionary<string, object> data, string field, FieldChange change)
    {
        var key = KeyOf(data, field);
        if (key is null || IsNothing(data[key]))
        {
            return (null, false);
        }

        if (ConvertValue(data[key], change) is not { } converted)
        {
            return (null, true);
        }

        if (SameValue(data[key], converted))
        {
            return (null, false);
        }

        return (new Dictionary<string, object>(data) { [key] = converted }, false);
    }

    /// <summary>The value a stored one becomes under a field change of kind convert, or null when it does not survive.</summary>
    public static object? ConvertValue(object value, FieldChange change) => FieldConversion.Convert(value, change);

    /// <summary>Whether two stored values are the same JSON, so a value of the new type that is already stored is not written again.</summary>
    internal static bool SameValue(object? a, object? b) =>
        JsonSerializer.SerializeToElement(a).GetRawText() == JsonSerializer.SerializeToElement(b).GetRawText();

    private static string? TextOf(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };

    /// <summary>The value of a default as a plain value, so no entry holds a reference into the package file's document.</summary>
    public static object ValueOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt64(out var whole) => whole,
        JsonValueKind.Number when value.TryGetDecimal(out var exact) => exact,
        JsonValueKind.Number => value.GetDouble(),
        _ => value.GetString() ?? string.Empty,
    };

    private static string? KeyOf(IReadOnlyDictionary<string, object> data, string field) =>
        data.Keys.FirstOrDefault(k => string.Equals(k, field, StringComparison.OrdinalIgnoreCase));

    /// <summary>No value: absent, null, or a JSON null, as the counts read an entry.</summary>
    private static bool IsNothing(object? value) =>
        value is null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined };
}
