namespace barakoCMS.Modules;

internal sealed partial class ModuleCatalogue
{
    internal const int MaxScreenLinks = 10;

    private static ModuleScreenLink[] TrimmedLinks(IReadOnlyList<ModuleScreenLink>? links) =>
        (links ?? []).Select(l => l with { Label = l.Label.Trim(), Values = l.Values ?? [] }).ToArray();

    /// <summary>The rules on a link that hold whatever the module's other screens are.</summary>
    private static string? LinksProblem(ModuleScreen screen)
    {
        var links = screen.Links ?? [];
        if (links.Count == 0)
        {
            return null;
        }

        if (screen.Kind is not (ModuleScreenKind.List or ModuleScreenKind.Table))
        {
            return $"a {screen.Kind} takes no links, only a list or a table does";
        }

        if (links.Count > MaxScreenLinks)
        {
            return $"a screen takes at most {MaxScreenLinks} links";
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            var problem = LinkProblem(link, screen.Fields ?? []) ?? (names.Add(link.Name) ? null : $"the link '{link.Name}' appears twice");
            if (problem is not null)
            {
                return problem;
            }
        }

        return null;
    }

    private static string? LinkProblem(ModuleScreenLink? link, IReadOnlyList<ModuleScreenField> fields)
    {
        if (link is null || link.Name is null || !CardIdPattern().IsMatch(link.Name))
        {
            return "a link name must be lowercase letters, digits and hyphens, 1 to 40 characters";
        }

        if (!IsPlainText(link.Label))
        {
            return $"the label of link '{link.Name}' must be 1 to {MaxScreenTextLength} characters with no control or format characters";
        }

        if (link.Screen is null || !CardIdPattern().IsMatch(link.Screen))
        {
            return $"the screen of link '{link.Name}' must be a slug: lowercase letters, digits and hyphens, 1 to 40 characters";
        }

        var values = link.Values ?? [];
        if (values.Count > MaxScreenFields)
        {
            return $"link '{link.Name}' takes at most {MaxScreenFields} values";
        }

        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            if (value is null || value.Target is null || !ScreenFieldNamePattern().IsMatch(value.Target))
            {
                return $"a value target of link '{link.Name}' must be a letter, then letters, digits and underscores, at most 60 characters";
            }

            if (value.Field is null || !HasField(fields, value.Field))
            {
                return $"the field '{Clean(value.Field, 60)}' of link '{link.Name}' is not one of the screen's fields";
            }

            if (!targets.Add(value.Target))
            {
                return $"the target '{value.Target}' appears twice in link '{link.Name}'";
            }
        }

        return null;
    }

    /// <summary>
    /// Drops each link whose target is not a kept screen of the module or does not take the values it
    /// carries. Runs after every screen is validated and the cap applied, so declaration order does not
    /// matter. A broken link is reported by module, screen, link and reason, and the screen stays.
    /// </summary>
    private static List<ModuleScreen> DropBrokenLinks(string module, List<ModuleScreen> kept, Action<string>? warn)
    {
        var bySlug = kept.ToDictionary(s => s.Slug, StringComparer.Ordinal);
        var result = new List<ModuleScreen>(kept.Count);
        foreach (var screen in kept)
        {
            if (screen.Links.Count == 0)
            {
                result.Add(screen);
                continue;
            }

            var good = new List<ModuleScreenLink>();
            foreach (var link in screen.Links)
            {
                var problem = TargetProblem(screen, link, bySlug);
                if (problem is null)
                {
                    good.Add(link);
                }
                else
                {
                    warn?.Invoke($"Module '{module}' console screen '{Clean(screen.Slug, 40)}' link '{Clean(link.Name, 40)}' dropped: {problem}.");
                }
            }

            result.Add(screen with { Links = good });
        }

        return result;
    }

    private static string? TargetProblem(ModuleScreen from, ModuleScreenLink link, Dictionary<string, ModuleScreen> bySlug)
    {
        if (string.Equals(link.Screen, from.Slug, StringComparison.Ordinal))
        {
            return "a link can not open its own screen";
        }

        if (!bySlug.TryGetValue(link.Screen, out var target))
        {
            return $"the screen '{Clean(link.Screen, 40)}' is not a kept screen of this module: it does not exist or was dropped";
        }

        var isForm = target.Kind == ModuleScreenKind.Form;
        foreach (var value in link.Values)
        {
            var known = isForm
                ? HasField(target.Fields, value.Target)
                : target.Parameters.Any(p => string.Equals(p.Name, value.Target, StringComparison.Ordinal));
            if (!known)
            {
                return $"'{value.Target}' is not {(isForm ? "a field" : "a parameter")} of the screen '{target.Slug}'";
            }
        }

        return null;
    }
}
