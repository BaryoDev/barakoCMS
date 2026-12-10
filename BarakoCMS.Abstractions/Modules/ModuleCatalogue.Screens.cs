using System.Text.RegularExpressions;

namespace barakoCMS.Modules;

internal sealed partial class ModuleCatalogue
{
    internal const int MaxScreensPerModule = 12;
    internal const int MaxScreenFields = 50;
    internal const int MaxScreenActions = 10;
    internal const int MaxScreenTextLength = 60;
    internal const int MaxScreenCapabilityLength = 60;
    internal const int MaxScreenOptionsPerList = 50;
    internal const int MaxScreenOptions = 200;
    internal const int MaxScreenOptionValueLength = 40;

    private static readonly string[] ActionMethods = ["POST", "PUT", "PATCH", "DELETE"];

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,59}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ScreenCapabilityPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ScreenContentTypePattern();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,59}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ScreenFieldNamePattern();

    [GeneratedRegex(@"\A/api/[A-Za-z0-9_-]+(/([A-Za-z0-9_-]+|\{[A-Za-z][A-Za-z0-9_]*\}))*\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ScreenPathPattern();

    /// <summary>
    /// The screens that pass the rules on <see cref="ModuleScreen"/>, ordered by position and then by
    /// declaration. A broken screen is dropped and reported by module name and slug, with control
    /// characters removed and the text cut, since the module wrote it. A field type is kept in the
    /// canonical spelling <paramref name="canonicalFieldType"/> gives, so an alias or a different case
    /// reaches the console as the registry writes it.
    /// </summary>
    private static IReadOnlyList<ModuleScreen> ValidateScreens(
        IBarakoModule module, Action<string>? warn, Func<string, string?>? canonicalFieldType)
    {
        var name = Clean(module.Name, 80);
        var kept = new List<ModuleScreen>();
        try
        {
            IReadOnlyList<ModuleScreen>? declared = module.ConsoleScreens;
            if (declared is null || declared.Count == 0)
            {
                return [];
            }

            var prefix = ValidPrefix(module.ConsoleRoutePrefix, name, warn);
            var slugs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var screen in declared)
            {
                if (screen is null)
                {
                    continue;
                }

                var problem = Problem(screen, slugs, prefix, canonicalFieldType)
                    ?? (kept.Count >= MaxScreensPerModule ? $"a module keeps at most {MaxScreensPerModule} screens" : null);
                if (problem is not null)
                {
                    warn?.Invoke($"Module '{name}' console screen '{Clean(screen.Slug, 40)}' dropped: {problem}.");
                    continue;
                }

                slugs.Add(screen.Slug);
                kept.Add(Trimmed(screen, canonicalFieldType));
            }

            // Inside the guard: one module's surprising data costs that module its screens, not the host.
            return DropBrokenLinks(name, kept, warn).Select((s, i) => (s, i)).OrderBy(x => x.s.Order).ThenBy(x => x.i).Select(x => x.s).ToArray();
        }
        catch (Exception ex)
        {
            warn?.Invoke($"Module '{name}' console screens ignored: reading them threw {ex.GetType().Name}.");
            return [];
        }
    }

    private static ModuleScreen Trimmed(ModuleScreen screen, Func<string, string?>? canonicalFieldType) => screen with
    {
        Title = screen.Title.Trim(),
        Fields = (screen.Fields ?? [])
            .Select(f => f with
            {
                Type = canonicalFieldType?.Invoke(f.Type) ?? f.Type,
                Label = f.Label?.Trim(),
                Options = TrimmedOptions(f.Options),
            })
            .ToArray(),
        Actions = (screen.Actions ?? []).Select(a => a with { Label = a.Label.Trim() }).ToArray(),
        Series = (screen.Series ?? []).Select(x => x with { Label = x.Label?.Trim(), Unit = x.Unit?.Trim() }).ToArray(),
        TotalsFields = (screen.TotalsFields ?? []).ToArray(),
        Parameters = TrimmedParameters(screen.Parameters),
        Links = TrimmedLinks(screen.Links),
        Stats = TrimmedStats(screen.Stats),
    };

    /// <summary>
    /// The prefix the module declares if it passes, read without a warning (the screens' own pass
    /// reports a bad one) and without letting a module that throws from the getter fail the catalogue.
    /// </summary>
    private static string? DeclaredPrefix(IBarakoModule module)
    {
        try
        {
            return ValidPrefix(module.ConsoleRoutePrefix, string.Empty, null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ValidPrefix(string? prefix, string moduleName, Action<string>? warn)
    {
        if (prefix is null)
        {
            return null;
        }

        if (prefix.Length > MaxCardRouteLength || !CardRoutePattern().IsMatch(prefix) || AuthRoutePattern().IsMatch(prefix))
        {
            warn?.Invoke($"Module '{moduleName}' console route prefix ignored: it must be a path under /api/ of at most {MaxCardRouteLength} characters, not under /api/auth.");
            return null;
        }

        return prefix;
    }

    private static string? Problem(
        ModuleScreen screen, HashSet<string> slugs, string? prefix, Func<string, string?>? canonicalFieldType)
    {
        return IdentityProblem(screen, slugs)
            ?? SourceProblem(screen, prefix)
            ?? FieldsProblem(screen.Fields ?? [], canonicalFieldType)
            ?? OptionsProblem(screen, canonicalFieldType)
            ?? ActionsProblem(screen.Actions ?? [], prefix, screen.Fields ?? [])
            ?? KindProblem(screen, canonicalFieldType)
            ?? ParametersProblem(screen, prefix)
            ?? LinksProblem(screen)
            ?? OptionBudgetProblem(screen);
    }

    private static string? IdentityProblem(ModuleScreen screen, HashSet<string> slugs)
    {
        if (screen.Kind is null || !ModuleScreenKind.All.Contains(screen.Kind))
        {
            return $"the kind must be one of {string.Join(", ", ModuleScreenKind.All)}";
        }

        if (screen.Slug is null || !CardIdPattern().IsMatch(screen.Slug))
        {
            return "the slug must be lowercase letters, digits and hyphens, 1 to 40 characters";
        }

        if (slugs.Contains(screen.Slug))
        {
            return "the slug is already used by another screen in this module";
        }

        if (!IsPlainText(screen.Title))
        {
            return $"the title must be 1 to {MaxScreenTextLength} characters with no control or format characters";
        }

        if (screen.Capability is null || !ScreenCapabilityPattern().IsMatch(screen.Capability))
        {
            return $"the capability must be lowercase letters, digits and underscores, starting with a letter, at most {MaxScreenCapabilityLength} characters";
        }

        return screen.Order < 0 ? "the order must be 0 or more" : null;
    }

    private static string? SourceProblem(ModuleScreen screen, string? prefix)
    {
        if (screen.ContentType is not null && screen.Route is not null)
        {
            return "set a content type or a route as the source, not both";
        }

        if (screen.ContentType is not null && !ScreenContentTypePattern().IsMatch(screen.ContentType))
        {
            return "the content type must be letters, digits, hyphens and underscores, 1 to 64 characters";
        }

        if (screen.Route is not null)
        {
            return PathProblem(screen.Route, prefix, "the route");
        }

        return null;
    }

    private static string? FieldsProblem(IReadOnlyList<ModuleScreenField> fields, Func<string, string?>? canonicalFieldType)
    {
        if (fields.Count > MaxScreenFields)
        {
            return $"a screen takes at most {MaxScreenFields} fields";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (field is null || field.Name is null || !ScreenFieldNamePattern().IsMatch(field.Name))
            {
                return "a field name must start with a letter, then letters, digits and underscores, at most 60 characters";
            }

            if (!names.Add(field.Name))
            {
                return $"the field '{Clean(field.Name, 60)}' appears twice";
            }

            if (string.IsNullOrEmpty(field.Type) || (canonicalFieldType is not null && canonicalFieldType(field.Type) is null))
            {
                return $"the field '{field.Name}' has an unknown field type '{Clean(field.Type, 40)}'";
            }

            if (field.Label is not null && !IsPlainText(field.Label))
            {
                return $"the label of field '{field.Name}' must be 1 to {MaxScreenTextLength} characters with no control or format characters";
            }
        }

        return null;
    }

    [GeneratedRegex(@"\{([A-Za-z][A-Za-z0-9_]*)\}", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ScreenPlaceholderPattern();

    private static string? ActionsProblem(
        IReadOnlyList<ModuleScreenAction> actions, string? prefix, IReadOnlyList<ModuleScreenField> fields)
    {
        if (actions.Count > MaxScreenActions)
        {
            return $"a screen takes at most {MaxScreenActions} actions";
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in actions)
        {
            if (action is null || action.Name is null || !CardIdPattern().IsMatch(action.Name))
            {
                return "an action name must be lowercase letters, digits and hyphens, 1 to 40 characters";
            }

            if (!names.Add(action.Name))
            {
                return $"the action '{action.Name}' appears twice";
            }

            if (!IsPlainText(action.Label))
            {
                return $"the label of action '{action.Name}' must be 1 to {MaxScreenTextLength} characters with no control or format characters";
            }

            if (action.Method is null || !ActionMethods.Contains(action.Method, StringComparer.Ordinal))
            {
                return $"the method of action '{action.Name}' must be one of {string.Join(", ", ActionMethods)}";
            }

            var path = PathProblem(action.Path, prefix, $"the path of action '{action.Name}'");
            if (path is not null)
            {
                return path;
            }

            var unfilled = ScreenPlaceholderPattern().Matches(action.Path)
                .Select(m => m.Groups[1].Value)
                .FirstOrDefault(name => !fields.Any(f => string.Equals(f.Name, name, StringComparison.Ordinal)));
            if (unfilled is not null)
            {
                return $"the path of action '{action.Name}' has a placeholder '{{{unfilled}}}' that is not a field of the screen";
            }
        }

        return null;
    }

    private static string? KindProblem(ModuleScreen screen, Func<string, string?>? canonicalFieldType)
    {
        var fields = screen.Fields?.Count ?? 0;
        var hasSource = screen.ContentType is not null || screen.Route is not null;
        switch (screen.Kind)
        {
            case ModuleScreenKind.Chart:
                return ChartProblem(screen, canonicalFieldType);
            case ModuleScreenKind.Table:
                return TableProblem(screen, canonicalFieldType);
            case ModuleScreenKind.Stats:
                return StatsProblem(screen, canonicalFieldType);
            case ModuleScreenKind.Form:
                if (fields == 0)
                {
                    return "a form needs at least one field";
                }

                return screen.ContentType is null && (screen.Actions?.Count ?? 0) == 0
                    ? "a form needs a content type to save to or at least one action"
                    : OtherKindParametersProblem(screen, allowChart: false, allowTotals: false, allowStats: false);
            default:
                if (!hasSource)
                {
                    return $"a {screen.Kind} needs a content type or a route";
                }

                if (fields == 0)
                {
                    return $"a {screen.Kind} needs at least one field";
                }

                return OtherKindParametersProblem(screen, allowChart: false, allowTotals: false, allowStats: false);
        }
    }

    private static string? PathProblem(string? path, string? prefix, string what)
    {
        if (path is null || path.Length > MaxCardRouteLength || !ScreenPathPattern().IsMatch(path) || AuthRoutePattern().IsMatch(path))
        {
            return $"{what} must be a path under /api/ of at most {MaxCardRouteLength} characters, with no query, '..', '//', scheme, host or backslash, and not under /api/auth";
        }

        if (prefix is null
            || !(path.Equals(prefix, StringComparison.Ordinal) || path.StartsWith(prefix + "/", StringComparison.Ordinal)))
        {
            return $"{what} is outside the module's route prefix";
        }

        return null;
    }

    private static bool IsPlainText(string? value)
    {
        var text = value?.Trim();
        return !string.IsNullOrEmpty(text) && text.Length <= MaxScreenTextLength && !PlainText.HasUnsafe(text);
    }
}
