using System.Text.Json;
using barakoCMS.Core.Validation;
using barakoCMS.Features.Config.Test;
using barakoCMS.Models;
using barakoCMS.Modules;
using Microsoft.Extensions.Logging;
using Serilog;

namespace barakoCMS.Features.Config.Packages;

/// <summary>What a module kind did for one entry: the data the entry should hold, or null when it needs nothing, or why the step cannot go on.</summary>
internal sealed record ModuleRewrite(Dictionary<string, object>? Data, string? Error);

/// <summary>
/// Calls the data step kinds modules added, and holds what they answer to what core allows. A kind is plain code run
/// inside the upgrade's transaction: what it throws is never read, so the answer gets a sentence written here and the log
/// the type of the exception, every sentence it returns is cleaned of credentials and cut, and what it answers for an
/// entry is a value for a field the step names, of that field's type, or the upgrade is refused.
/// </summary>
internal static class DataStepKindCalls
{
    /// <summary>The most problems one kind may report for one step.</summary>
    public const int MaxProblems = 5;

    private const int Shown = 300;

    /// <summary>The sentences the kind returns for a step, cleaned and cut. One sentence when it throws.</summary>
    public static IReadOnlyList<string> Problems(DataStep step, IDataStepKind kind)
    {
        try
        {
            return [.. (kind.Validate(step.Fields ?? [], WithOf(step)) ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p)).Take(MaxProblems)
                .Select(p => $"Data step '{step.Id}': {ConfigTestText.Clean(p, Shown)}")];
        }
        catch (Exception ex)
        {
            Log.Warning("A module's data step kind {Kind} threw {ExceptionType} while checking a step", DataStepReader.Clip(step.Kind), ex.GetType().Name);
            return [$"Data step '{step.Id}': the module's check of this step ended with an error, and its text is not shown."];
        }
    }

    /// <summary>The step's <c>with</c> object, or an empty object when it has none.</summary>
    public static JsonElement WithOf(DataStep step) =>
        step.With.ValueKind == JsonValueKind.Object ? step.With : JsonSerializer.SerializeToElement(new { });

    /// <summary>
    /// What the kind says one entry becomes. The kind is handed a copy of the entry's values of the fields the step names, and the names the type
    /// spells for the step's fields. What it answers is written only for those fields and only as a string, a number or
    /// a boolean that the field's type accepts, in 1000 characters at most. Anything else, or an exception, is an error
    /// that names the step and holds no text of the module's and no value. The log line goes through the host's logger
    /// when one is given, and through the static one when not.
    /// </summary>
    public static ModuleRewrite Rewrite(DataStep step, IDataStepKind kind, ContentTypeDefinition definition, IReadOnlyDictionary<string, object> data, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        var names = (step.Fields ?? []).Select(n => definition.Fields?.FirstOrDefault(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase))?.Name ?? n).ToList();
        try
        {
            // The kind reads what the step names and nothing else: the plan checked those fields are Public, and the rest of the entry is not its to read.
            var named = data.Where(kv => names.Any(n => string.Equals(n, kv.Key, StringComparison.OrdinalIgnoreCase))).ToDictionary(kv => kv.Key, kv => kv.Value);
            var answer = kind.Rewrite(named, names, WithOf(step));
            return answer is null or { Count: 0 } ? new ModuleRewrite(null, null) : Merge(step, definition, names, data, answer);
        }
        catch (Exception ex)
        {
            // What the kind answers is read inside this try too: a value that cannot be serialized ends the step with the same sentence.
            if (logger is not null)
            {
                logger.LogWarning("A module's data step kind {Kind} threw {ExceptionType} while rewriting an entry", DataStepReader.Clip(step.Kind), ex.GetType().Name);
                return new ModuleRewrite(null, Threw(step));
            }

            Log.Warning("A module's data step kind {Kind} threw {ExceptionType} while rewriting an entry", DataStepReader.Clip(step.Kind), ex.GetType().Name);
            return new ModuleRewrite(null, Threw(step));
        }
    }

    public static string Threw(DataStep step) =>
        $"Data step '{step.Id}': the module's code ended with an error, and its text is not shown. Nothing was applied.";

    private static ModuleRewrite Merge(
        DataStep step, ContentTypeDefinition definition, List<string> names, IReadOnlyDictionary<string, object> data, IReadOnlyDictionary<string, object> answer)
    {
        var merged = new Dictionary<string, object>(data);
        var changed = false;
        foreach (var (name, value) in answer)
        {
            var field = definition.Fields?.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase) && names.Contains(f.Name, StringComparer.Ordinal));
            if (field is null || ValueOf(field, value) is not { } stored)
            {
                return new ModuleRewrite(null, $"Data step '{step.Id}': the module's code answered a value for a field the step does not name, or one that is not a value of its field's type. Nothing was applied.");
            }

            var key = merged.Keys.FirstOrDefault(k => string.Equals(k, field.Name, StringComparison.OrdinalIgnoreCase)) ?? field.Name;
            changed |= !merged.TryGetValue(key, out var held) || !DataStepRewrite.SameValue(held, stored);
            merged[key] = stored;
        }

        return new ModuleRewrite(changed ? merged : null, null);
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The plain value to store for what a kind answered, or null when it is not a string, a number or a boolean the field accepts.</summary>
    private static object? ValueOf(FieldDefinition field, object? value)
    {
        if (value is null || string.IsNullOrWhiteSpace(field.Type) || field.Multiple || value is JsonElement { ValueKind: JsonValueKind.Object or JsonValueKind.Array })
        {
            return null;
        }

        // The serializer writes a half of a surrogate pair as the replacement character, which would store a value no one wrote, so it ends the step like an answer that cannot be serialized.
        if (value is string text && HasLoneSurrogate(text))
        {
            throw new ArgumentException("The answer holds an unpaired surrogate.");
        }

        var element = JsonSerializer.SerializeToElement(value);
        var length = element.ValueKind == JsonValueKind.String ? element.GetString()!.Length : element.GetRawText().Length;
        if (element.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            || length > DataStep.MaxValueLength
            || !FieldTypeRegistry.IsValidValue(field.Type, element))
        {
            return null;
        }

        return string.Equals(field.Type, "choice", StringComparison.OrdinalIgnoreCase)
            && !(field.Options ?? []).Any(o => o is not null && string.Equals(o.Value, element.GetString(), StringComparison.Ordinal))
            ? null
            : DataStepRewrite.ValueOf(element);
    }
}
