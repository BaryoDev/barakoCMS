namespace barakoCMS.Modules;

internal sealed partial class ModuleCatalogue
{
    internal const int MaxScreenStats = 8;

    private static ModuleScreenStat[] TrimmedStats(IReadOnlyList<ModuleScreenStat>? stats) =>
        (stats ?? []).Select(s => s with { Label = s.Label?.Trim(), Unit = s.Unit?.Trim() }).ToArray();

    /// <summary>
    /// The rules on a <c>stats</c> screen: a fixed route, and 1 to 8 tiles that name numeric fields of
    /// the screen, each field used once across values and previous values.
    /// </summary>
    private static string? StatsProblem(ModuleScreen screen, Func<string, string?>? canonicalFieldType)
    {
        if (screen.Route is null)
        {
            return "a stats screen needs a route that returns the numbers";
        }

        if (screen.Route.Contains('{'))
        {
            return "the route of a stats screen can not hold a {placeholder}: the console has no row to fill it from";
        }

        var fields = screen.Fields ?? [];
        if (fields.Count == 0)
        {
            return "a stats screen needs at least one field";
        }

        var stats = screen.Stats ?? [];
        if (stats.Count == 0)
        {
            return "a stats screen needs at least one stat";
        }

        if (stats.Count > MaxScreenStats)
        {
            return $"a stats screen takes at most {MaxScreenStats} stats";
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stat in stats)
        {
            var problem = stat is null ? "a stat must name a field" : StatProblem(stat, fields, used, canonicalFieldType);
            if (problem is not null)
            {
                return problem;
            }
        }

        return OtherKindParametersProblem(screen, allowChart: false, allowTotals: false, allowStats: true);
    }

    private static string? StatProblem(
        ModuleScreenStat stat, IReadOnlyList<ModuleScreenField> fields, HashSet<string> used, Func<string, string?>? canonicalFieldType)
    {
        var problem = StatFieldProblem(stat.Field, "stat field", fields, used, canonicalFieldType);
        if (problem is not null)
        {
            return problem;
        }

        if (stat.PreviousField is not null)
        {
            if (string.Equals(stat.PreviousField, stat.Field, StringComparison.Ordinal))
            {
                return $"the previous field of stat '{stat.Field}' is the same field as its value";
            }

            problem = StatFieldProblem(stat.PreviousField, "previous field", fields, used, canonicalFieldType);
            if (problem is not null)
            {
                return problem;
            }
        }

        if ((stat.Label is not null && !IsPlainText(stat.Label)) || (stat.Unit is not null && !IsPlainText(stat.Unit)))
        {
            return $"the label and unit of stat '{stat.Field}' must be 1 to {MaxScreenTextLength} characters with no control or format characters";
        }

        return stat.GoodWhen is not null && !ModuleScreenGoodWhen.All.Contains(stat.GoodWhen, StringComparer.Ordinal)
            ? $"the good when of stat '{stat.Field}' must be one of {string.Join(", ", ModuleScreenGoodWhen.All)}"
            : null;
    }

    /// <summary>
    /// A field a stat reads: one of the screen's fields, numeric, with no options, and not named by
    /// another stat or as another stat's previous field.
    /// </summary>
    private static string? StatFieldProblem(
        string? name, string role, IReadOnlyList<ModuleScreenField> fields, HashSet<string> used, Func<string, string?>? canonicalFieldType)
    {
        var field = name is null ? null : fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
        if (field is null)
        {
            return $"the {role} '{Clean(name, 60)}' is not one of the screen's fields";
        }

        if (!IsNumericFieldType(field.Type, canonicalFieldType))
        {
            return $"the {role} '{field.Name}' must be a numeric field, not '{Clean(field.Type, 40)}'";
        }

        if (field.Options is { Count: > 0 })
        {
            return $"the {role} '{field.Name}' can not have options: a stat is a number";
        }

        return used.Add(field.Name) ? null : $"the field '{field.Name}' is used by more than one stat or previous field";
    }
}
