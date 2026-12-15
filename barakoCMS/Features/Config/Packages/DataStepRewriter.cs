using barakoCMS.Core;
using barakoCMS.Core.Validation;
using barakoCMS.Models;

namespace barakoCMS.Features.Config.Packages;

/// <summary>What one step does to one entry: the data it should hold, or null when it needs nothing. Lost says a convert met a value that does not survive, and Error why the step cannot go on.</summary>
internal sealed record StepRewrite(Dictionary<string, object>? Data, bool Lost = false, string? Error = null);

/// <summary>
/// Picks what a step does to an entry by its kind, with the field names as the type spells them. The plan counts with it
/// and the install writes with it, so the two read an entry alike.
/// </summary>
internal static class DataStepRewriter
{
    /// <summary>The names of the fields a step writes, as the step spells them. The type has to declare each.</summary>
    public static IEnumerable<string> Written(DataStep step) => step.Kind switch
    {
        DataStepKinds.RenameField => [step.To!],
        DataStepKinds.SetDefault or DataStepKinds.Convert => [step.Field!],
        _ => step.Fields ?? [],
    };

    /// <summary>The field's name as the type spells it, or null for a field the type does not declare.</summary>
    public static string? Declared(ContentTypeDefinition definition, string name) =>
        definition.Fields?.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))?.Name;

    public static StepRewrite Apply(DataStep step, ContentTypeDefinition definition, IReadOnlyDictionary<string, object> data, ModuleDataStepKinds? kinds, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        string Name(string name) => Declared(definition, name) ?? name;
        switch (step.Kind)
        {
            case DataStepKinds.RenameField:
                return new(DataStepRewrite.Rename(data, step.From!, Name(step.To!)));
            case DataStepKinds.SetDefault:
                return new(DataStepRewrite.SetDefault(data, Name(step.Field!), DataStepRewrite.ValueOf(step.Value)));
            case DataStepKinds.SplitField:
                return new(DataStepRewrite.Split(data, step.Field!, Name(step.Fields![0]), Name(step.Fields[1]), step.Separator!));
            case DataStepKinds.Convert:
                var field = definition.Fields.FieldNamed(step.Field);
                var target = FieldTypeRegistry.CanonicalName(field?.Type);
                if (field is null || target is null)
                {
                    return new(null, Error: $"Data step '{step.Id}': '{step.Field}' is not a field of '{step.Type}' that a convert can read. Nothing was applied.");
                }

                var (converted, lost) = DataStepRewrite.Convert(data, field.Name, DataStepRules.Change(field, target, step.Map));
                return new(converted, lost);
            default:
                return kinds?.Find(step.Kind) is { } kind
                    ? Module(DataStepKindCalls.Rewrite(step, kind, definition, data, logger))
                    : new(null, Error: $"Data step '{step.Id}': no module on this server adds the data step kind '{DataStepReader.Clip(step.Kind)}'. Nothing was applied.");
        }
    }

    private static StepRewrite Module(ModuleRewrite answered) => new(answered.Data, Error: answered.Error);
}
