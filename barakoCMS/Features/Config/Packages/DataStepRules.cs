using System.Text.Json;
using barakoCMS.Core;
using barakoCMS.Core.Validation;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// The checks of a file's data steps against the file's own <c>contentTypes</c> section: the type and
/// the fields a step names are declared, a step does not touch a field the server fills or a rule names,
/// and a default is a value of its field's type. A plan and an install run the same checks, so they
/// refuse the same files for the same reasons.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here reads an entry, takes a lock or writes. A rollup over the type is looked for by name in
/// the definitions, the file's own and the tenant's other types, and not through
/// <see cref="RollupFields.BreaksAsync"/>, which takes the type's exclusive lock on the request's
/// session, where the engine's own sessions would then wait for it. An error names the step by id, the
/// type and the field, and never holds the value of a default. A type the tenant holds that the file
/// does not declare is read for its rollups and lines, and an error says only that one exists, since the
/// caller's right to read the tenant's content types is checked after the file is.
/// </para>
/// </remarks>
internal static class DataStepRules
{
    private const string TypesSection = "contentTypes";

    /// <summary>A content type a rule reads from: one the file declares, named by its key, or one the tenant holds, which an error does not name.</summary>
    private sealed record Declared(string? Name, ContentTypeDefinition Type)
    {
        public string Label => Name is null ? "a content type this tenant holds" : $"'{Name}'";
    }

    /// <summary>What is wrong with the steps, reading the tenant's other content types too, for a rollup that reads a field.</summary>
    public static async Task<List<string>> CheckAsync(
        IReadOnlyList<DataStep> steps, ParsedConfig parsed, IDocumentSession session, CancellationToken ct)
    {
        if (steps.Count == 0)
        {
            return [];
        }

        return Check(steps, parsed, await session.Query<ContentTypeDefinition>().ToListAsync(ct));
    }

    public static List<string> Check(IReadOnlyList<DataStep> steps, ParsedConfig parsed, IReadOnlyList<ContentTypeDefinition>? stored = null)
    {
        var errors = new List<string>();
        var types = TypesOf(parsed);
        var all = types.Where(t => t.Value is not null).Select(t => new Declared(t.Key, t.Value!))
            .Concat((stored ?? []).Where(s => !types.ContainsKey(ContentTypeName.Normalize(s.Name))).Select(s => new Declared(null, s)))
            .ToList();

        foreach (var step in steps)
        {
            if (!types.TryGetValue(ContentTypeName.Normalize(step.Type), out var type))
            {
                errors.Add($"Data step '{step.Id}': '{step.Type}' is not a content type of this file's {TypesSection} section.");
            }
            else if (type is null)
            {
                errors.Add($"Data step '{step.Id}': the content type '{step.Type}' cannot be read.");
            }
            else
            {
                errors.AddRange(step.Kind == DataStepKinds.RenameField ? RenameErrors(step, type, all) : DefaultErrors(step, type, all));
            }
        }

        return errors;
    }

    /// <summary>
    /// What the installed file says about the field a listed rename moves values from: it is not a field
    /// the server fills, and it is Public, as the field change route requires of the field it renames.
    /// </summary>
    public static List<string> AgainstInstalled(IEnumerable<DataStep> listed, ParsedConfig installed)
    {
        var errors = new List<string>();
        var types = TypesOf(installed);
        foreach (var step in listed.Where(s => s.Kind == DataStepKinds.RenameField))
        {
            if (types.GetValueOrDefault(ContentTypeName.Normalize(step.Type)) is { } type && type.Fields.FieldNamed(step.From) is { } field)
            {
                errors.AddRange(KindErrors(step, field, "in the installed file"));
                errors.AddRange(PublicErrors(step, field, "in the installed file"));
            }
        }

        return errors;
    }

    /// <summary>The file's content types by normalized name, or null for one that cannot be read (the engine says why).</summary>
    private static Dictionary<string, ContentTypeDefinition?> TypesOf(ParsedConfig parsed)
    {
        var types = new Dictionary<string, ContentTypeDefinition?>(StringComparer.Ordinal);
        if (parsed.Sections.TryGetValue(TypesSection, out var documents))
        {
            foreach (var (key, document) in documents)
            {
                types[ContentTypeName.Normalize(key)] = ConfigJson.Read<ContentTypeDefinition>(key, document, []);
            }
        }

        return types;
    }

    private static List<string> RenameErrors(DataStep step, ContentTypeDefinition type, List<Declared> all)
    {
        if (string.Equals(step.From, step.To, StringComparison.OrdinalIgnoreCase))
        {
            return [$"Data step '{step.Id}': 'from' and 'to' are one name, and fields are matched ignoring case."];
        }

        var errors = new List<string>();
        if (type.Fields.FieldNamed(step.From) is not null)
        {
            errors.Add($"Data step '{step.Id}': '{step.From}' is still a field of '{step.Type}'. A rename moves the values to a field that replaces it, and a copy is not a rename. Take '{step.From}' out of the type.");
        }

        errors.AddRange(NamedErrors(step, step.From!, type, all));
        if (type.Fields.FieldNamed(step.To) is not { } target)
        {
            errors.Add($"Data step '{step.Id}': '{step.To}' is not a field of '{step.Type}'.");
            return errors;
        }

        errors.AddRange(KindErrors(step, target, "in this file"));
        errors.AddRange(PublicErrors(step, target, "in this file"));
        errors.AddRange(NamedErrors(step, target.Name, type, all));
        return errors;
    }

    private static List<string> DefaultErrors(DataStep step, ContentTypeDefinition type, List<Declared> all)
    {
        if (type.Fields.FieldNamed(step.Field) is not { } field)
        {
            return [$"Data step '{step.Id}': '{step.Field}' is not a field of '{step.Type}'."];
        }

        var errors = KindErrors(step, field, "in this file");
        errors.AddRange(NamedErrors(step, field.Name, type, all));
        errors.AddRange(ValueErrors(step, field));
        return errors;
    }

    /// <summary>A field the server fills: a token, a computed field or a rollup. A step never moves or sets one.</summary>
    private static List<string> KindErrors(DataStep step, FieldDefinition field, string where)
    {
        var errors = new List<string>();
        if (TokenFields.IsToken(field.Type))
        {
            errors.Add($"Data step '{step.Id}': '{field.Name}' holds a token {where}. A data step does not move or set a token field.");
        }

        if (ComputedFields.IsComputed(field))
        {
            errors.Add($"Data step '{step.Id}': '{field.Name}' is computed {where}, and the server fills it.");
        }

        if (RollupFields.IsRollup(field))
        {
            errors.Add($"Data step '{step.Id}': '{field.Name}' is a rollup {where}, and the server fills it.");
        }

        return errors;
    }

    /// <summary>The refusal of the field change route for a rename: values under a name the type does not declare are not masked by reads.</summary>
    private static List<string> PublicErrors(DataStep step, FieldDefinition field, string where) =>
        field.Sensitivity == SensitivityLevel.Public
            ? []
            : [$"Data step '{step.Id}': '{field.Name}' is {field.Sensitivity} {where}. Its values would sit under a name the type does not declare, where reads do not mask them, so only a Public field is renamed."];

    /// <summary>What the type's rules, the lines of a header and the rollups over the type say about a field name.</summary>
    private static List<string> NamedErrors(DataStep step, string field, ContentTypeDefinition type, List<Declared> all)
    {
        var named = FieldNames.NamedBy(type, field);
        named.AddRange(all.Where(h => h.Type.Lines is { } l && SameType(l.ContentType, step.Type)
                && (Same(l.ParentField, field) || Same(l.LineAmountField, field)))
            .Select(h => $"the lines of {h.Label}"));
        named.AddRange(all.SelectMany(h => h.Type.Fields
            .Where(f => f?.Rollup is { } r && SameType(r.From, step.Type)
                && (Same(r.Via, field) || Same(r.Field, field) || Same(RollupFields.WindowFieldOf(r), field)))
            .Select(f => h.Name is null ? "a rollup of a content type this tenant holds" : $"the rollup '{h.Name}.{f.Name}'")));

        return named.Count == 0
            ? []
            : [$"Data step '{step.Id}': '{field}' is named by {string.Join(", ", named)}. Take it out of them first."];
    }

    private static List<string> ValueErrors(DataStep step, FieldDefinition field)
    {
        var value = step.Value;
        if (field.Multiple)
        {
            return [$"Data step '{step.Id}': '{field.Name}' holds a list, and a default is one value."];
        }

        if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
        {
            return [$"Data step '{step.Id}': the value is one string, number or boolean. A list, an object or null is not accepted."];
        }

        if (LengthOf(value) is not { } length || length > DataStep.MaxValueLength)
        {
            return [$"Data step '{step.Id}': the value is text of at most {DataStep.MaxValueLength} characters."];
        }

        if (!FieldTypeRegistry.IsValidValue(field.Type, value))
        {
            return [$"Data step '{step.Id}': the value is not a value of type '{field.Type}', the type of '{field.Name}'."];
        }

        return string.Equals(field.Type, "choice", StringComparison.OrdinalIgnoreCase)
            && !(field.Options ?? []).Any(o => o is not null && string.Equals(o.Value, value.GetString(), StringComparison.Ordinal))
            ? [$"Data step '{step.Id}': the value is not one of the options of '{field.Name}'."]
            : [];
    }

    /// <summary>The characters of a string value, or of a number or boolean as written. Null for text that is not valid Unicode.</summary>
    private static int? LengthOf(JsonElement value)
    {
        try
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString()!.Length : value.GetRawText().Length;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool SameType(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && ContentTypeName.Normalize(a) == ContentTypeName.Normalize(b);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
