using System.Text.Json;

namespace barakoCMS.Features.Config.Packages;

/// <summary>Reads the keys of the steps beyond a rename and a default: a split, a convert and a step of a module's kind.</summary>
internal static partial class DataStepReader
{
    private static DataStep ReadSplit(JsonElement item, string label, string id, string type, List<string> errors)
    {
        var field = FieldText(item, "field", label, errors);
        var into = NameList(item, "into", label, errors, 2, 2);
        var separator = SeparatorOf(item, label, errors);
        return new DataStep(id, DataStepKinds.SplitField, type, null, null, field, default) { Fields = into, Separator = separator };
    }

    private static DataStep ReadConvert(JsonElement item, string label, string id, string type, List<string> errors)
    {
        var field = FieldText(item, "field", label, errors);
        return new DataStep(id, DataStepKinds.Convert, type, null, null, field, default) { Map = MapOf(item, label, errors) };
    }

    private static DataStep ReadModuleStep(JsonElement item, string label, string kind, string id, string type, List<string> errors)
    {
        var fields = NameList(item, "fields", label, errors, 1, DataStep.MaxModuleFields);
        return new DataStep(id, kind, type, null, null, null, default) { Fields = fields, With = WithOf(item, label, errors) };
    }

    /// <summary>A list of field names, each as a type declares one, with none twice (fields are matched ignoring case).</summary>
    private static List<string> NameList(JsonElement item, string name, string label, List<string> errors, int min, int max)
    {
        var names = new List<string>();
        if (!item.TryGetProperty(name, out var list))
        {
            errors.Add($"'{label}': '{name}' is required.");
            return names;
        }

        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() < min || list.GetArrayLength() > max)
        {
            errors.Add($"'{label}': '{name}' is a list of {(min == max ? min.ToString() : $"{min} to {max}")} field names.");
            return names;
        }

        foreach (var element in list.EnumerateArray())
        {
            var text = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
            if (string.IsNullOrWhiteSpace(text) || text.Length > DataStep.MaxNameLength || !text.All(char.IsAsciiLetterOrDigit))
            {
                errors.Add($"'{label}': each of '{name}' is a field name, letters and digits only.");
                return [];
            }

            names.Add(text);
        }

        if (names.Select(n => n.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Count() != names.Count)
        {
            errors.Add($"'{label}': '{name}' names one field twice, and fields are matched ignoring case.");
        }

        return names;
    }

    /// <summary>A literal text of 1 to 20 characters. Any character is allowed, a space and a line break included, and it is never read as a pattern.</summary>
    private static string? SeparatorOf(JsonElement item, string label, List<string> errors)
    {
        if (!item.TryGetProperty("separator", out var value))
        {
            errors.Add($"'{label}': 'separator' is required.");
            return null;
        }

        var text = StringOrNull(value);
        if (string.IsNullOrEmpty(text) || text.Length > DataStep.MaxSeparatorLength)
        {
            errors.Add($"'{label}': 'separator' is a literal text of 1 to {DataStep.MaxSeparatorLength} characters.");
            return null;
        }

        return text;
    }

    /// <summary>The pairs of a convert: at most 100, text of 1 to 200 characters on both sides, no key twice, and no value that is also a key, so a step run twice maps nothing the second time.</summary>
    private static Dictionary<string, string>? MapOf(JsonElement item, string label, List<string> errors)
    {
        if (!item.TryGetProperty("map", out var map) || map.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{label}': 'map' is required, and is an object of text values. It may be empty.");
            return null;
        }

        if (map.EnumerateObject().Count() > DataStep.MaxMapEntries)
        {
            errors.Add($"'{label}': 'map' holds more than {DataStep.MaxMapEntries} pairs.");
            return null;
        }

        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in map.EnumerateObject())
        {
            var value = property.Value.ValueKind == JsonValueKind.String ? StringOrNull(property.Value) : null;
            var key = property.Name;
            if (!IsMapText(key) || !IsMapText(value))
            {
                errors.Add($"'{label}': each pair of 'map' is text of 1 to {DataStep.MaxMapTextLength} characters on both sides.");
                return null;
            }

            if (!pairs.TryAdd(key, value!))
            {
                errors.Add($"'{label}': 'map' holds one key twice.");
                return null;
            }
        }

        if (pairs.Values.Any(pairs.ContainsKey))
        {
            errors.Add($"'{label}': a value of 'map' is also a key of it. Map each value once, so running the step again changes nothing.");
            return null;
        }

        return pairs;
    }

    private static bool IsMapText(string? text) => !string.IsNullOrEmpty(text) && text.Length <= DataStep.MaxMapTextLength;

    /// <summary>The step's <c>with</c> object: optional, an object, and at most 4000 characters as compact JSON.</summary>
    private static JsonElement WithOf(JsonElement item, string label, List<string> errors)
    {
        if (!item.TryGetProperty("with", out var with))
        {
            return default;
        }

        if (with.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{label}': 'with' is an object.");
            return default;
        }

        if (JsonSerializer.Serialize(with).Length > DataStep.MaxWithLength)
        {
            errors.Add($"'{label}': 'with' is at most {DataStep.MaxWithLength} characters.");
            return default;
        }

        return with.Clone();
    }

    private static string? StringOrNull(JsonElement value)
    {
        try
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
