using System.Text.Json;

namespace barakoCMS.Features.Config.Packages;

/// <summary>The kinds of data step a package header can declare. Each has fixed keys and nothing in it is evaluated.</summary>
internal static class DataStepKinds
{
    /// <summary>Moves the value held under one field name to another and drops the old key.</summary>
    public const string RenameField = "renameField";

    /// <summary>Sets one value on the entries that hold none under a field.</summary>
    public const string SetDefault = "setDefault";

    /// <summary>Splits the text under one field into two fields on a literal separator and drops the old key.</summary>
    public const string SplitField = "splitField";

    /// <summary>Gives the values of one field the type the file declares for it, looking each up in a literal mapping first.</summary>
    public const string Convert = "convert";

    /// <summary>The kinds core runs. A module kind is never one of these: its key has a dot.</summary>
    public static readonly IReadOnlyList<string> BuiltIn = [RenameField, SetDefault, SplitField, Convert];
}

/// <summary>
/// A change to the entries a tenant already holds that a package version makes along with its
/// configuration. The file declares it, and it is checked against the file's own content types.
/// </summary>
/// <remarks>
/// <paramref name="From"/> and <paramref name="To"/> are set for a rename, <paramref name="Field"/> and
/// <paramref name="Value"/> for a default. A split has its source in <see cref="Field"/>, its two targets in
/// <see cref="Fields"/> and its <see cref="Separator"/>, a convert its field and its <see cref="Map"/>, and a step of a
/// module kind the fields it may write and its <see cref="With"/>. The value, the separator, the map and
/// <c>with</c> are data the file supplies: they are never put in a query, a note, an error or an audit entry.
/// </remarks>
internal sealed record DataStep(string Id, string Kind, string Type, string? From, string? To, string? Field, JsonElement Value)
{
    /// <summary>The fields a split writes, first then second, or the fields a module step may write.</summary>
    public IReadOnlyList<string>? Fields { get; init; }

    /// <summary>The literal text a split cuts at.</summary>
    public string? Separator { get; init; }

    /// <summary>For a convert, the value each stored text becomes before it is read as the field's type.</summary>
    public IReadOnlyDictionary<string, string>? Map { get; init; }

    /// <summary>The step's own object for a module kind, or nothing when the step has none.</summary>
    public JsonElement With { get; init; }

    /// <summary>The longest separator of a split, in characters.</summary>
    public const int MaxSeparatorLength = 20;

    /// <summary>The most pairs a convert maps.</summary>
    public const int MaxMapEntries = 100;

    /// <summary>The longest text a convert maps or maps to, in characters.</summary>
    public const int MaxMapTextLength = 200;

    /// <summary>The most fields a step of a module kind may write.</summary>
    public const int MaxModuleFields = 10;

    /// <summary>The longest <c>with</c> object of a module step, as compact JSON.</summary>
    public const int MaxWithLength = 4000;

    /// <summary>The most steps a file declares, the number of modules a header requires.</summary>
    public const int MaxSteps = 50;

    /// <summary>The most characters a default value holds, the length of a package description.</summary>
    public const int MaxValueLength = 1000;

    /// <summary>The most characters of an id, as long as a package name.</summary>
    public const int MaxIdLength = 64;

    /// <summary>The most characters of a type or a field name in a step.</summary>
    public const int MaxNameLength = 128;

    /// <summary>The most entries the steps of one upgrade rewrite, the number of documents a config section takes.</summary>
    public const int MaxEntriesPerUpgrade = 5000;

    /// <summary>The most seconds the steps of one upgrade run for, held in the upgrade's transaction.</summary>
    public const int MaxRunSeconds = 30;
}

/// <summary>Reads the <c>package.dataSteps</c> array of a header, or says each thing wrong with it.</summary>
internal static partial class DataStepReader
{
    private static readonly Dictionary<string, string[]> Keys = new(StringComparer.Ordinal)
    {
        [DataStepKinds.RenameField] = ["id", "kind", "type", "from", "to"],
        [DataStepKinds.SetDefault] = ["id", "kind", "type", "field", "value"],
        [DataStepKinds.SplitField] = ["id", "kind", "type", "field", "into", "separator"],
        [DataStepKinds.Convert] = ["id", "kind", "type", "field", "map"],
    };

    /// <summary>The keys of a step of a kind a module adds: the module's own values go in <c>with</c>.</summary>
    private static readonly string[] ModuleKeys = ["id", "kind", "type", "fields", "with"];

    public static List<DataStep> Read(JsonElement list, List<string> errors)
    {
        var path = $"{PackageManifest.Key}.dataSteps";
        if (list.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"'{path}' must be an array of steps.");
            return [];
        }

        // Counted before any step is read, so the work a file asks for is bounded.
        if (list.GetArrayLength() > DataStep.MaxSteps)
        {
            errors.Add($"'{path}' holds {list.GetArrayLength()} steps, and at most {DataStep.MaxSteps} are accepted.");
            return [];
        }

        var steps = new List<DataStep>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            var at = $"{path}[{index++}]";
            if (ReadStep(item, at, errors) is not { } step)
            {
                continue;
            }

            if (!ids.Add(step.Id))
            {
                errors.Add($"'{at}': the id '{step.Id}' is used by another step. An id is unique in the file.");
            }

            steps.Add(step);
        }

        return steps;
    }

    private static DataStep? ReadStep(JsonElement item, string at, List<string> errors)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{at}' must be an object.");
            return null;
        }

        var before = errors.Count;
        var id = Text(item, "id", at, errors, DataStep.MaxIdLength);
        if (id is not null && !IsId(id))
        {
            errors.Add($"'{at}': 'id' is lowercase letters, digits and dashes, and 2 to {DataStep.MaxIdLength} characters.");
            id = null;
        }

        var label = id is null ? at : $"{at} ('{id}')";
        var kind = Text(item, "kind", label, errors, DataStep.MaxNameLength);
        if (kind is null || !AllowedKeys(kind, out var allowed))
        {
            if (kind is not null)
            {
                errors.Add($"'{label}': '{Clip(kind)}' is not a data step kind. The kinds are {string.Join(", ", Keys.Keys.Order(StringComparer.Ordinal))}, and a kind a module adds, written as Module.kind.");
            }

            return null;
        }

        foreach (var property in item.EnumerateObject().Where(p => !allowed.Contains(p.Name, StringComparer.Ordinal)))
        {
            errors.Add($"'{label}': '{Clip(property.Name)}' is not a key of a {kind} step. It takes {string.Join(", ", allowed)}.");
        }

        var type = Text(item, "type", label, errors, DataStep.MaxNameLength);
        var step = Build(kind, item, label, id ?? string.Empty, type ?? string.Empty, errors);
        return errors.Count == before ? step : null;
    }

    private static bool AllowedKeys(string kind, out string[] allowed)
    {
        if (Keys.TryGetValue(kind, out allowed!))
        {
            return true;
        }

        allowed = ModuleKeys;
        return kind.Contains('.', StringComparison.Ordinal);
    }

    private static DataStep Build(string kind, JsonElement item, string label, string id, string type, List<string> errors) => kind switch
    {
        DataStepKinds.RenameField => new DataStep(id, kind, type,
            FieldText(item, "from", label, errors), FieldText(item, "to", label, errors), null, default),
        DataStepKinds.SetDefault => new DataStep(id, kind, type, null, null, FieldText(item, "field", label, errors), ValueOf(item, label, errors)),
        DataStepKinds.SplitField => ReadSplit(item, label, id, type, errors),
        DataStepKinds.Convert => ReadConvert(item, label, id, type, errors),
        _ => ReadModuleStep(item, label, kind, id, type, errors),
    };

    /// <summary>A field name as a type declares one: letters and digits, so it is never more than a name where it is used.</summary>
    private static string? FieldText(JsonElement item, string name, string label, List<string> errors)
    {
        var text = Text(item, name, label, errors, DataStep.MaxNameLength);
        if (text is not null && !text.All(char.IsAsciiLetterOrDigit))
        {
            errors.Add($"'{label}': '{name}' is a field name, letters and digits only.");
            return null;
        }

        return text;
    }

    private static JsonElement ValueOf(JsonElement item, string label, List<string> errors)
    {
        if (item.TryGetProperty("value", out var value))
        {
            return value.Clone();
        }

        errors.Add($"'{label}': 'value' is required.");
        return default;
    }

    private static string? Text(JsonElement item, string name, string label, List<string> errors, int max)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            errors.Add($"'{label}': '{name}' is required.");
            return null;
        }

        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > max || text.Any(char.IsControl))
        {
            errors.Add($"'{label}': '{name}' must be a non-empty string of at most {max} characters with no control character.");
            return null;
        }

        return text;
    }

    private static bool IsId(string id) =>
        id.Length is >= 2 and <= DataStep.MaxIdLength
        && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    /// <summary>A key name of a file as an error may echo it: cut short, with a control character shown as a question mark.</summary>
    internal static string Clip(string value) =>
        string.Concat(value.Take(40).Select(c => char.IsControl(c) ? '?' : c)) + (value.Length > 40 ? "..." : string.Empty);
}
