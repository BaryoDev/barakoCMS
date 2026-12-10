using System.Globalization;
using System.Text.RegularExpressions;

namespace barakoCMS.Modules;

internal sealed partial class ModuleCatalogue
{
    internal const int MaxScreenParameters = 8;

    // The paging names of PaginationModels, the sort names the console sends, and the token name some
    // clients put in a query. A parameter by one of these would collide with what a route already reads.
    private static readonly string[] ReservedParameterNames =
        ["page", "pageSize", "sortOrder", "sortBy", "skip", "take", "access_token"];

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:+-]{0,39}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ParameterStringPattern();

    [GeneratedRegex(@"\A-?[0-9]{1,9}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ParameterIntPattern();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ParameterDatePattern();

    private static ModuleScreenParameter[] TrimmedParameters(IReadOnlyList<ModuleScreenParameter>? parameters) =>
        (parameters ?? []).Select(p => p with { Label = p.Label?.Trim(), Choices = TrimmedOptions(p.Choices) }).ToArray();

    private static string? ParametersProblem(ModuleScreen screen, string? prefix)
    {
        var parameters = screen.Parameters ?? [];
        if (parameters.Count == 0)
        {
            return null;
        }

        if (screen.Route is null || screen.Kind == ModuleScreenKind.Form)
        {
            return "a screen needs a route to send parameters to, and a form takes none";
        }

        if (parameters.Count > MaxScreenParameters)
        {
            return $"a screen takes at most {MaxScreenParameters} parameters";
        }

        var placeholders = ScreenPlaceholderPattern().Matches(screen.Route).Select(m => m.Groups[1].Value).ToList();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters)
        {
            var problem = ParameterProblem(parameter, placeholders, prefix) ?? (names.Add(parameter.Name) ? null : $"the parameter '{parameter.Name}' appears twice");
            if (problem is not null)
            {
                return problem;
            }
        }

        return null;
    }

    private static string? ParameterProblem(ModuleScreenParameter? parameter, List<string> placeholders, string? prefix)
    {
        if (parameter is null || parameter.Name is null || !ScreenFieldNamePattern().IsMatch(parameter.Name))
        {
            return "a parameter name must be a letter, then letters, digits and underscores, at most 60 characters";
        }

        var name = parameter.Name;
        if (ReservedParameterNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            || placeholders.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return $"the parameter name '{name}' is reserved or is a placeholder of the route";
        }

        if (parameter.Type is null || !ModuleScreenParameterType.All.Contains(parameter.Type))
        {
            return $"the type of parameter '{name}' must be one of {string.Join(", ", ModuleScreenParameterType.All)}";
        }

        if (parameter.Label is not null && !IsPlainText(parameter.Label))
        {
            return $"the label of parameter '{name}' must be 1 to {MaxScreenTextLength} characters with no control or format characters";
        }

        if (parameter.Default is not null && !ParameterValueFits(parameter.Type, parameter.Default))
        {
            return $"the default of parameter '{name}' does not fit its type {parameter.Type}";
        }

        return ChoicesRouteProblem(parameter, prefix) ?? ChoicesProblem(parameter);
    }

    private static string? ChoicesProblem(ModuleScreenParameter parameter)
    {
        var choices = parameter.Choices ?? [];
        if (choices.Count == 0)
        {
            return null;
        }

        var name = parameter.Name;
        if (parameter.Type is not (ModuleScreenParameterType.String or ModuleScreenParameterType.Int))
        {
            return $"parameter '{name}' has choices but its type {parameter.Type} is not string or int";
        }

        if (choices.Count > MaxScreenOptionsPerList)
        {
            return $"parameter '{name}' takes at most {MaxScreenOptionsPerList} choices";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var choice in choices)
        {
            var problem = OptionProblem(choice, $"parameter '{name}'");
            if (problem is null && !ParameterValueFits(parameter.Type, choice.Value))
            {
                problem = $"a choice value of parameter '{name}' does not fit its type {parameter.Type}";
            }

            if (problem is null && !seen.Add(choice.Value))
            {
                problem = $"a choice value appears twice in parameter '{name}'";
            }

            if (problem is not null)
            {
                return problem;
            }
        }

        return parameter.Default is not null && !seen.Contains(parameter.Default)
            ? $"the default of parameter '{name}' is not one of its choices"
            : null;
    }

    /// <summary>Whether a literal fits a parameter type. Strict, so a value never needs encoding to be safe.</summary>
    private static bool ParameterValueFits(string type, string value) => type switch
    {
        ModuleScreenParameterType.String => ParameterStringPattern().IsMatch(value),
        ModuleScreenParameterType.Int => ParameterIntPattern().IsMatch(value),
        ModuleScreenParameterType.Bool => value is "true" or "false",
        ModuleScreenParameterType.Date => ParameterDatePattern().IsMatch(value)
            && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        _ => false,
    };
}
