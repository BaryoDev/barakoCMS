namespace barakoCMS.Modules;

internal sealed partial class ModuleCatalogue
{
    internal const int MaxChartSeries = 8;

    // The canonical numeric types of FieldTypeRegistry.IsNumericType, which a test keeps in step.
    private static readonly string[] NumericFieldTypes = ["int", "decimal", "money"];

    private static string? ChartProblem(ModuleScreen screen, Func<string, string?>? canonicalFieldType)
    {
        if (screen.Route is null)
        {
            return "a chart needs a route that returns the series";
        }

        if (screen.Route.Contains('{'))
        {
            return "the route of a chart can not hold a {placeholder}: the console has no row to fill it from";
        }

        if ((screen.Fields?.Count ?? 0) == 0)
        {
            return "a chart needs at least one field";
        }

        if (screen.ChartType is null || !ModuleScreenChartType.All.Contains(screen.ChartType))
        {
            return $"the chart type must be one of {string.Join(", ", ModuleScreenChartType.All)}";
        }

        var fields = screen.Fields!;
        if (screen.XField is null || !HasField(fields, screen.XField))
        {
            return "a chart needs an x field that is one of the screen's fields";
        }

        return SeriesProblem(screen, fields, canonicalFieldType)
            ?? OtherKindParametersProblem(screen, allowChart: true, allowTotals: false, allowStats: false);
    }

    private static string? SeriesProblem(
        ModuleScreen screen, IReadOnlyList<ModuleScreenField> fields, Func<string, string?>? canonicalFieldType)
    {
        var series = screen.Series ?? [];
        if (series.Count == 0)
        {
            return "a chart needs at least one series";
        }

        if (series.Count > MaxChartSeries)
        {
            return $"a chart takes at most {MaxChartSeries} series";
        }

        if (series.Count > 1 && screen.ChartType is ModuleScreenChartType.Pie or ModuleScreenChartType.Donut)
        {
            return $"a {screen.ChartType} chart takes one series";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in series)
        {
            var problem = entry is null ? "a series must name a field" : SeriesEntryProblem(entry, fields, canonicalFieldType);
            if (problem is not null)
            {
                return problem;
            }

            if (!seen.Add(entry!.Field))
            {
                return $"the series field '{Clean(entry.Field, 60)}' appears twice";
            }
        }

        return null;
    }

    private static string? SeriesEntryProblem(
        ModuleScreenSeries entry, IReadOnlyList<ModuleScreenField> fields, Func<string, string?>? canonicalFieldType)
    {
        var field = entry.Field is null ? null : fields.FirstOrDefault(f => string.Equals(f.Name, entry.Field, StringComparison.Ordinal));
        if (field is null)
        {
            return $"the series field '{Clean(entry.Field, 60)}' is not one of the screen's fields";
        }

        if (!IsNumericFieldType(field.Type, canonicalFieldType))
        {
            return $"the series field '{field.Name}' must be a numeric field, not '{Clean(field.Type, 40)}'";
        }

        if ((entry.Label is not null && !IsPlainText(entry.Label)) || (entry.Unit is not null && !IsPlainText(entry.Unit)))
        {
            return $"the label and unit of series '{field.Name}' must be 1 to {MaxScreenTextLength} characters with no control or format characters";
        }

        return null;
    }

    private static string? TableProblem(ModuleScreen screen, Func<string, string?>? canonicalFieldType)
    {
        if (screen.Route is null)
        {
            return "a table needs a route that returns the rows and their totals";
        }

        if (screen.Route.Contains('{'))
        {
            return "the route of a table can not hold a {placeholder}: the console has no row to fill it from";
        }

        var fields = screen.Fields ?? [];
        if (fields.Count == 0)
        {
            return "a table needs at least one field";
        }

        var totals = screen.TotalsFields ?? [];
        if (totals.Count == 0)
        {
            return "a table needs at least one totals field";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in totals)
        {
            var field = name is null ? null : fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
            if (field is null)
            {
                return $"the totals field '{Clean(name, 60)}' is not one of the screen's fields";
            }

            if (!IsNumericFieldType(field.Type, canonicalFieldType))
            {
                return $"the totals field '{field.Name}' must be a numeric field, not '{Clean(field.Type, 40)}'";
            }

            if (!seen.Add(name!))
            {
                return $"the totals field '{field.Name}' appears twice";
            }
        }

        return OtherKindParametersProblem(screen, allowChart: false, allowTotals: true, allowStats: false);
    }

    private static string? OtherKindParametersProblem(ModuleScreen screen, bool allowChart, bool allowTotals, bool allowStats)
    {
        var what = screen.Kind == ModuleScreenKind.Stats ? "a stats screen" : $"a {screen.Kind}";
        if (!allowChart && (screen.ChartType is not null || screen.XField is not null || (screen.Series?.Count ?? 0) > 0))
        {
            return $"{what} takes no chart type, x field or series";
        }

        if (!allowTotals && (screen.TotalsFields?.Count ?? 0) > 0)
        {
            return $"{what} takes no totals fields";
        }

        return !allowStats && (screen.Stats?.Count ?? 0) > 0 ? $"{what} takes no stats" : null;
    }

    private static bool HasField(IReadOnlyList<ModuleScreenField> fields, string name) =>
        fields.Any(f => string.Equals(f.Name, name, StringComparison.Ordinal));

    private static bool IsNumericFieldType(string? type, Func<string, string?>? canonicalFieldType)
    {
        var name = type is null ? null : canonicalFieldType?.Invoke(type) ?? type;
        return name is not null && NumericFieldTypes.Contains(name, StringComparer.OrdinalIgnoreCase);
    }
}
