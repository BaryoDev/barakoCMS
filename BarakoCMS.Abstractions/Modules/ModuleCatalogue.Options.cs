using System.Text.RegularExpressions;

namespace barakoCMS.Modules;

internal sealed partial class ModuleCatalogue
{
    // The canonical field types a closed list can sit on. A choice field is a string the screen
    // names the values of, and a number with labels is a number the console can still match.
    private static readonly string[] OptionFieldTypes = ["string", "int", "choice"];

    [GeneratedRegex(@"\A-?(0|[1-9][0-9]*)\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex OptionIntegerPattern();

    private static ModuleScreenOption[] TrimmedOptions(IReadOnlyList<ModuleScreenOption>? options) =>
        (options ?? []).Select(o => o with { Label = o.Label.Trim() }).ToArray();

    /// <summary>
    /// The rules on the options of each field. A field a series plots or a table totals has none, since
    /// a number with labels is not a number to sum or plot. The x field of a chart may have them.
    /// </summary>
    private static string? OptionsProblem(ModuleScreen screen, Func<string, string?>? canonicalFieldType)
    {
        var numbers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in (screen.Series ?? []).Select(x => x?.Field).Concat(screen.TotalsFields ?? []))
        {
            if (name is not null)
            {
                numbers.Add(name);
            }
        }

        foreach (var field in screen.Fields ?? [])
        {
            if (field.Options is null || field.Options.Count == 0)
            {
                continue;
            }

            var problem = FieldOptionsProblem(field, numbers.Contains(field.Name), canonicalFieldType);
            if (problem is not null)
            {
                return problem;
            }
        }

        return null;
    }

    private static string? FieldOptionsProblem(ModuleScreenField field, bool isNumber, Func<string, string?>? canonicalFieldType)
    {
        var type = canonicalFieldType?.Invoke(field.Type) ?? field.Type;
        if (!OptionFieldTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
        {
            return $"the field '{field.Name}' has options but its type '{Clean(field.Type, 40)}' is not one of {string.Join(", ", OptionFieldTypes)}";
        }

        if (isNumber)
        {
            return $"the field '{field.Name}' is plotted or totaled, so it can not have options";
        }

        if (field.Options.Count > MaxScreenOptionsPerList)
        {
            return $"the field '{field.Name}' takes at most {MaxScreenOptionsPerList} options";
        }

        var integer = string.Equals(type, "int", StringComparison.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in field.Options)
        {
            var problem = OptionProblem(option, $"field '{field.Name}'");
            if (problem is null && integer && !OptionIntegerPattern().IsMatch(option.Value))
            {
                problem = $"an option value of the int field '{field.Name}' must be an integer without a plus sign or leading zeros";
            }

            if (problem is null && !seen.Add(option.Value))
            {
                problem = $"an option value appears twice in field '{field.Name}'";
            }

            if (problem is not null)
            {
                return problem;
            }
        }

        return null;
    }

    /// <summary>The value and label rules every option shares, on a field or on a parameter.</summary>
    private static string? OptionProblem(ModuleScreenOption? option, string where)
    {
        if (option is null || !IsOptionValue(option.Value))
        {
            return $"an option value of {where} must be 1 to {MaxScreenOptionValueLength} characters with no control, format, line separator or paragraph separator characters";
        }

        return IsPlainText(option.Label)
            ? null
            : $"an option label of {where} must be 1 to {MaxScreenTextLength} characters with no control or format characters";
    }

    private static bool IsOptionValue(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= MaxScreenOptionValueLength && !PlainText.HasUnsafe(value);

    /// <summary>
    /// The most options a screen holds in all, field options and parameter choices together, since
    /// the answer carries every one of them to every caller who sees the screen.
    /// </summary>
    private static string? OptionBudgetProblem(ModuleScreen screen)
    {
        var total = (screen.Fields ?? []).Sum(f => f?.Options?.Count ?? 0)
            + (screen.Parameters ?? []).Sum(p => p?.Choices?.Count ?? 0);
        return total > MaxScreenOptions ? $"a screen takes at most {MaxScreenOptions} options in all" : null;
    }
}
