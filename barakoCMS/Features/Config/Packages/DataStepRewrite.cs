using System.Text.Json;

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
