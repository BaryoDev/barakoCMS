using barakoCMS.Core;
using barakoCMS.Core.Validation;
using barakoCMS.Models;

namespace barakoCMS.Features.Config.Packages;

/// <summary>The checks of the kinds beyond a rename and a default: a split, a convert and a step of a module's kind.</summary>
internal static partial class DataStepRules
{
    private static readonly string[] TextTypes = ["string", "text"];

    private static List<string> ErrorsOf(DataStep step, ContentTypeDefinition type, List<Declared> all, string where, ModuleDataStepKinds? kinds) => step.Kind switch
    {
        DataStepKinds.RenameField => RenameErrors(step, type, all, where),
        DataStepKinds.SetDefault => DefaultErrors(step, type, all, where),
        DataStepKinds.SplitField => SplitErrors(step, type, all, where),
        DataStepKinds.Convert => ConvertErrors(step, type, all, where),
        _ => [.. ModuleFieldErrors(step, type, all, where), .. (where == InFile ? ModuleKindErrors(step, kinds) : [])],
    };

    /// <summary>
    /// A step counts its entries before any step runs, so a split, a convert or a module step that names a field an
    /// earlier step of the same type names would find other entries than it counted, and an install of it would be
    /// refused whatever the plan said. It is refused here, with the two ids.
    /// </summary>
    private static IEnumerable<string> OrderErrors(IReadOnlyList<DataStep> steps)
    {
        for (var i = 1; i < steps.Count; i++)
        {
            var step = steps[i];
            // A rename or a default is counted by the presence of a value, which a convert or a module step leaves as it is, but a split moves its source
            // away, so a rename or a default after one counts entries that no longer hold the value and says more than the step does.
            var plain = step.Kind is DataStepKinds.RenameField or DataStepKinds.SetDefault;
            var mine = DataStepRun.FieldsOf(step);
            var earlier = steps.Take(i).FirstOrDefault(e =>
                string.Equals(ContentTypeName.Normalize(e.Type), ContentTypeName.Normalize(step.Type), StringComparison.Ordinal)
                && (!plain || e.Kind == DataStepKinds.SplitField)
                && DataStepRun.FieldsOf(e).Any(mine.Contains));
            if (earlier is not null)
            {
                yield return $"Data step '{step.Id}': it names a field that the earlier step '{earlier.Id}' of '{step.Type}' names. A {step.Kind} step is counted against the entries as they are before any step runs, so give the two steps to two versions of the package.";
            }
        }
    }

    private static List<string> SplitErrors(DataStep step, ContentTypeDefinition type, List<Declared> all, string where)
    {
        var errors = new List<string>();
        string[] names = [step.Field!, .. step.Fields ?? []];
        if (names.Select(n => n.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Count() != names.Length)
        {
            return [$"Data step '{step.Id}': the field to split and the two it splits into are three names, and fields are matched ignoring case."];
        }

        if (type.Fields.FieldNamed(step.Field) is not null)
        {
            errors.Add($"Data step '{step.Id}': '{step.Field}' is still a field of '{step.Type}'. A split moves the text to two fields that replace it, and a copy is not a move. Take '{step.Field}' out of the type.");
        }

        errors.AddRange(NamedErrors(step, step.Field!, type, all));
        foreach (var name in step.Fields ?? [])
        {
            if (type.Fields.FieldNamed(name) is not { } target)
            {
                errors.Add($"Data step '{step.Id}': '{name}' is not a field of '{step.Type}'.");
                continue;
            }

            errors.AddRange(KindErrors(step, target, where));
            errors.AddRange(SplitPublicErrors(step, target, where, source: false));
            errors.AddRange(TextErrors(step, target, where));
            errors.AddRange(NamedErrors(step, target.Name, type, all));
        }

        return errors;
    }

    /// <summary>A split reads and writes text: a string or text field that holds one value.</summary>
    private static List<string> TextErrors(DataStep step, FieldDefinition field, string where) =>
        !field.Multiple && TextTypes.Contains(FieldTypeRegistry.CanonicalName(field.Type) ?? string.Empty, StringComparer.Ordinal)
            ? []
            : [$"Data step '{step.Id}': '{field.Name}' is a {field.Type}{(field.Multiple ? " list" : string.Empty)} field {where}, and a split reads and writes text, a string or text field that holds one value."];

    private static List<string> ConvertErrors(DataStep step, ContentTypeDefinition type, List<Declared> all, string where)
    {
        if (type.Fields.FieldNamed(step.Field) is not { } field)
        {
            return [$"Data step '{step.Id}': '{step.Field}' is not a field of '{step.Type}'."];
        }

        var errors = KindErrors(step, field, where);
        errors.AddRange(NotReadErrors(step, field, where));
        errors.AddRange(NamedErrors(step, field.Name, type, all));
        var target = FieldTypeRegistry.CanonicalName(field.Type);
        if (field.Multiple || target is null || !FieldConversion.Targets.Contains(target))
        {
            errors.Add($"Data step '{step.Id}': '{field.Name}' is {(field.Multiple ? "a list" : $"a {field.Type} field")} {where}. A convert gives one value the type of its field, and a field converts to one of {string.Join(", ", FieldConversion.Targets)}.");
            return errors;
        }

        var bad = (step.Map ?? new Dictionary<string, string>()).Values.Count(v => DataStepRewrite.ConvertValue(v, Change(field, target, null)) is null);
        if (bad > 0)
        {
            errors.Add($"Data step '{step.Id}': {bad} value(s) of the map are not values of type '{target}', the type of '{field.Name}'{(target == "choice" ? " (a choice takes one of its options)" : string.Empty)}.");
        }

        return errors;
    }

    /// <summary>The change a convert is the same as, so the field change's own conversion reads the values.</summary>
    internal static FieldChange Change(FieldDefinition field, string target, IReadOnlyDictionary<string, string>? map) => new()
    {
        ToType = target,
        Options = field.Options,
        Mapping = map is null ? null : new Dictionary<string, string>(map, StringComparer.Ordinal),
    };

    private static List<string> ModuleFieldErrors(DataStep step, ContentTypeDefinition type, List<Declared> all, string where)
    {
        var errors = new List<string>();
        foreach (var name in step.Fields ?? [])
        {
            if (type.Fields.FieldNamed(name) is not { } field)
            {
                errors.Add($"Data step '{step.Id}': '{name}' is not a field of '{step.Type}'.");
                continue;
            }

            errors.AddRange(KindErrors(step, field, where));
            errors.AddRange(NotReadErrors(step, field, where));
            errors.AddRange(NamedErrors(step, field.Name, type, all));
            if (field.Multiple)
            {
                errors.Add($"Data step '{step.Id}': '{field.Name}' holds a list, and a module step writes one value.");
            }
        }

        return errors;
    }

    /// <summary>
    /// A convert and a module's step read the values of the fields they name and answer counts of what they found, so a field
    /// a reader of the plan may not read (anything but Public) is refused, as a split and a rename refuse their source.
    /// The sentence names the field and no value.
    /// </summary>
    internal static List<string> NotReadErrors(DataStep step, FieldDefinition field, string where) =>
        field.Sensitivity == SensitivityLevel.Public
            ? []
            : [$"Data step '{step.Id}': '{field.Name}' is {field.Sensitivity} {where}, and a {(step.Kind == DataStepKinds.Convert ? "convert" : "module step")} would report counts of its values. Only a Public field is read by a step that counts what it finds."];

    private static List<string> ModuleKindErrors(DataStep step, ModuleDataStepKinds? kinds) =>
        kinds?.Find(step.Kind) is { } kind
            ? [.. DataStepKindCalls.Problems(step, kind)]
            : [$"Data step '{step.Id}': no module on this server adds the data step kind '{DataStepReader.Clip(step.Kind)}'. Install the module that adds it, or take the step out."];

    /// <summary>True when the incoming file holds the field and it is not Public, which the check of the file already refused, so the installed file is not named a second time for the step.</summary>
    private static bool NotPublicInFile(DataStep step, string? name, Dictionary<string, ContentTypeDefinition?> incoming) =>
        incoming.GetValueOrDefault(ContentTypeName.Normalize(step.Type))?.Fields.FieldNamed(name) is { } field && field.Sensitivity != SensitivityLevel.Public;

    /// <summary>What the installed file says about the fields a listed split or convert reads: they are not fields the server fills, and a split's source is Public text.</summary>
    private static List<string> KindsAgainstInstalled(
        IEnumerable<DataStep> listed, Dictionary<string, ContentTypeDefinition?> types, Dictionary<string, ContentTypeDefinition?> incoming)
    {
        var errors = new List<string>();
        foreach (var step in listed.Where(s => s.Kind is DataStepKinds.SplitField or DataStepKinds.Convert))
        {
            if (types.GetValueOrDefault(ContentTypeName.Normalize(step.Type)) is not { } type || type.Fields.FieldNamed(step.Field) is not { } field)
            {
                continue;
            }

            const string installed = "in the installed file";
            errors.AddRange(KindErrors(step, field, installed));
            if (step.Kind == DataStepKinds.Convert && !NotPublicInFile(step, step.Field, incoming))
            {
                errors.AddRange(NotReadErrors(step, field, installed));
            }

            if (step.Kind == DataStepKinds.SplitField)
            {
                errors.AddRange(SplitPublicErrors(step, field, installed, source: true));
                errors.AddRange(TextErrors(step, field, installed));
            }
            else if (field.Multiple || !FieldConversion.Sources.Contains(field.Type.ToLowerInvariant()))
            {
                errors.Add($"Data step '{step.Id}': '{field.Name}' is {(field.Multiple ? "a list" : $"a {field.Type} field")} {installed}, and a convert reads one plain value of one of {string.Join(", ", FieldConversion.Sources)}.");
            }
        }

        foreach (var step in listed.Where(s => s.Kind is not (DataStepKinds.RenameField or DataStepKinds.SetDefault or DataStepKinds.SplitField or DataStepKinds.Convert)))
        {
            if (types.GetValueOrDefault(ContentTypeName.Normalize(step.Type)) is not { } type)
            {
                continue;
            }

            errors.AddRange((step.Fields ?? []).Where(n => !NotPublicInFile(step, n, incoming)).Select(n => type.Fields.FieldNamed(n)).OfType<FieldDefinition>()
                .SelectMany(f => NotReadErrors(step, f, "in the installed file")));
        }

        return errors;
    }
}
