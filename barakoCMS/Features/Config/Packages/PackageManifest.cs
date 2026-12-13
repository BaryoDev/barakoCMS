using System.Text.Json;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// The header of a solution package: what it is called, which version it is, and what it needs.
/// </summary>
/// <remarks>
/// <para>
/// A solution package file is a configuration document with one more top-level key, <c>package</c>.
/// Everything else in it is read by the config engine, which is why a package can carry nothing
/// that config apply cannot. The header has no member that runs anything, and a key it does not
/// know is refused by name. Its <c>dataSteps</c> are data, a closed list of kinds with fixed keys
/// (see <see cref="DataStep"/>), and nothing in them is evaluated.
/// </para>
/// </remarks>
internal sealed record PackageManifest(
    string Name, string Version, string? Title, string? Description, PackageRequires Requires, IReadOnlyList<DataStep> DataSteps)
{
    /// <summary>The top-level key that holds the header.</summary>
    public const string Key = "package";

    public const int MaxModules = 50;

    public const int MaxTitle = 120;

    public const int MaxDescription = 1000;

    public const int MaxModuleName = 64;

    private static readonly HashSet<string> HeaderKeys = new(StringComparer.Ordinal)
    {
        "name", "version", "title", "description", "requires", "dataSteps",
    };

    /// <summary>
    /// Reads the header of <paramref name="document"/> and checks the sections it carries, or says each
    /// thing wrong with them.
    /// </summary>
    /// <remarks><paramref name="sections"/> names the sections the server knows, and whether each is configuration and not data.</remarks>
    public static (PackageManifest? Manifest, List<string> Errors) Parse(
        JsonElement document, IReadOnlyDictionary<string, bool> sections)
    {
        var errors = new List<string>();
        if (document.ValueKind != JsonValueKind.Object)
        {
            return (null, ["A solution package is a JSON object."]);
        }

        if (!document.TryGetProperty(Key, out var header))
        {
            return (null, [$"A solution package has a '{Key}' header with its name and version."]);
        }

        foreach (var name in sections.Where(s => !s.Value && document.TryGetProperty(s.Key, out _)).Select(s => s.Key))
        {
            errors.Add($"'{name}' is data, not configuration, and a solution package does not carry it.");
        }

        var manifest = ReadHeader(header, errors);
        return (errors.Count == 0 ? manifest : null, errors);
    }

    private static PackageManifest? ReadHeader(JsonElement header, List<string> errors)
    {
        if (header.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{Key}' must be an object.");
            return null;
        }

        foreach (var property in header.EnumerateObject().Where(p => !HeaderKeys.Contains(p.Name)))
        {
            errors.Add($"'{Key}.{property.Name}' is not a header key. The header holds {string.Join(", ", HeaderKeys.Order(StringComparer.Ordinal))} and nothing that runs.");
        }

        var name = Text(header, "name", errors, required: true, max: 64);
        if (name is not null && !IsName(name))
        {
            errors.Add($"'{Key}.name' is lowercase letters, digits and dashes, starts with a letter, does not end with a dash, and is 2 to 64 characters.");
        }

        var version = Text(header, "version", errors, required: true, max: SemVer.MaxLength);
        if (version is not null && !SemVer.TryParse(version, out _, out var why))
        {
            errors.Add($"'{Key}.version' is not a semantic version: {why}.");
        }

        var title = Text(header, "title", errors, required: false, max: MaxTitle);
        var description = Text(header, "description", errors, required: false, max: MaxDescription);
        var requires = header.TryGetProperty("requires", out var needs) ? ReadRequires(needs, errors) : new PackageRequires();
        var steps = header.TryGetProperty("dataSteps", out var listed) ? DataStepReader.Read(listed, errors) : [];

        return errors.Count > 0 ? null : new PackageManifest(name!, version!, title, description, requires, steps);
    }

    private static string? Text(JsonElement header, string name, List<string> errors, bool required, int max)
    {
        if (!header.TryGetProperty(name, out var value))
        {
            if (required)
            {
                errors.Add($"'{Key}.{name}' is required.");
            }

            return null;
        }

        string? text;
        try
        {
            text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            text = null;
        }

        if (text is null || (required && text.Length == 0))
        {
            errors.Add($"'{Key}.{name}' must be {(required ? "a non-empty " : "a ")}string.");
            return null;
        }

        if (text.Length > max)
        {
            errors.Add($"'{Key}.{name}' is at most {max} characters.");
            return null;
        }

        if (text.Any(char.IsControl))
        {
            errors.Add($"'{Key}.{name}' holds a control character.");
            return null;
        }

        return text;
    }

    private static PackageRequires ReadRequires(JsonElement needs, List<string> errors)
    {
        var requires = new PackageRequires();
        if (needs.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{Key}.requires' must be an object.");
            return requires;
        }

        foreach (var property in needs.EnumerateObject())
        {
            switch (property.Name)
            {
                case "core":
                    requires.Core = Range($"{Key}.requires.core", property.Value, errors, allowEmpty: false);
                    break;
                case "modules":
                    ReadModules(property.Value, requires, errors);
                    break;
                default:
                    errors.Add($"'{Key}.requires.{property.Name}' is not a requirement. A package can require 'core' and 'modules'.");
                    break;
            }
        }

        return requires;
    }

    private static void ReadModules(JsonElement modules, PackageRequires requires, List<string> errors)
    {
        if (modules.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{Key}.requires.modules' must be an object from a module's name to a version range.");
            return;
        }

        var seen = 0;
        foreach (var module in modules.EnumerateObject())
        {
            if (++seen > MaxModules)
            {
                errors.Add($"'{Key}.requires.modules' names at most {MaxModules} modules.");
                return;
            }

            if (!IsModuleName(module.Name))
            {
                errors.Add($"'{Key}.requires.modules.{Clip(module.Name)}' is not a module name: letters, digits, dots, dashes and underscores, from a letter, at most {MaxModuleName} characters.");
                continue;
            }

            if (Range($"{Key}.requires.modules.{module.Name}", module.Value, errors, allowEmpty: true) is { } range)
            {
                requires.Modules[module.Name] = range;
            }
        }
    }

    private static string? Range(string path, JsonElement value, List<string> errors, bool allowEmpty)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (text is null)
        {
            errors.Add($"'{path}' must be a version range as a string{(allowEmpty ? ", or an empty string for any version" : string.Empty)}.");
            return null;
        }

        if (allowEmpty && text.Length == 0)
        {
            return text;
        }

        if (!SemVerRange.TryParse(text, out _, out var why))
        {
            errors.Add($"'{path}' is not a version range: {why}.");
            return null;
        }

        return text;
    }

    private static string Clip(string value) => value.Length <= 40 ? value : value[..40] + "...";

    internal static bool IsName(string name) =>
        name.Length is >= 2 and <= 64
        && name[0] is >= 'a' and <= 'z'
        && name[^1] != '-'
        && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    private static bool IsModuleName(string name) =>
        name.Length is >= 1 and <= MaxModuleName
        && name[0] is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')
        && name.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-' or '_');
}
