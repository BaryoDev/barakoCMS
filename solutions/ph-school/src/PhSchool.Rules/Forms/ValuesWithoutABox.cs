namespace PhSchool.Rules.Forms;

/// <summary>Finds what the data says and a form does not, such as a name extension on a form that has no box for it.</summary>
internal static class ValuesWithoutABox
{
    /// <param name="shown">Every path the form writes, with any number or star for the place in a list.</param>
    /// <param name="data">Every value the form was given.</param>
    public static IEnumerable<DrawProblem> Find(IEnumerable<string> shown, FormData data)
    {
        // A value where the form expects a list or an object has a problem of its own, so what a path starts with counts too.
        HashSet<string> known = [.. shown
            .Select(path => path.Split('.').Select(step => step.All(char.IsAsciiDigit) ? "*" : step).ToArray())
            .SelectMany(steps => steps.Select((_, last) => string.Join('.', steps[..(last + 1)])))];
        HashSet<string> left = [];
        Collect(data, "", known, left);
        return left.Order(StringComparer.Ordinal).Select(path => new DrawProblem(DrawProblemKind.NoBox, "", "", path));
    }

    public static IEnumerable<string> PathsOf(FormLayout layout) => layout.Sheets.SelectMany(sheet =>
        sheet.Cells.SelectMany(cell => PathsOf(cell, "")).Concat(sheet.Blocks.SelectMany(block => block.Cells.SelectMany(cell => PathsOf(cell, block.List + ".*.")))));

    private static IEnumerable<string> PathsOf(CellLayout cell, string under)
    {
        IEnumerable<string> paths = cell.Bind is not null ? [cell.Bind]
            : cell.Template is not null ? TemplateText.Split(cell.Template)!.Where(part => part.IsPath).Select(part => part.Value)
            : cell.Total is TotalLayout { Field: string field } total ? total.Blocks.Select(_ => field)
            : [];
        return paths.Where(path => path[0] != '#').Select(path => path[0] == '/' ? path[1..] : under + path);
    }

    private static void Collect(FormData data, string path, HashSet<string> known, HashSet<string> left)
    {
        switch (data)
        {
            case FormObject inner:
                foreach ((string name, FormData value) in inner.Fields)
                {
                    Collect(value, path.Length == 0 ? name : $"{path}.{name}", known, left);
                }

                break;
            case FormList list:
                foreach (FormData item in list.Items)
                {
                    Collect(item, $"{path}.*", known, left);
                }

                break;
            case FormBlank:
                break;
            default:
                if (!known.Contains(path))
                {
                    left.Add(path);
                }

                break;
        }
    }
}
