using System.Globalization;

namespace PhSchool.Rules.Forms;

/// <summary>Finds lists longer than the rows a form prints for them, such as a sixth school year where five fit.</summary>
internal static class ListsWithoutARow
{
    public static IEnumerable<DrawProblem> Find(FormLayout layout, FormData data)
    {
        HashSet<DrawProblem> problems = [.. In(layout.Sheets.SelectMany(sheet => sheet.Cells.Select(cell => (sheet.Name, cell))), data, "")];
        foreach (SheetLayout sheet in layout.Sheets)
        {
            foreach (BlockLayout block in sheet.Blocks)
            {
                IReadOnlyList<FormData> items = (data.Find(block.List) as FormList)?.Items ?? [];
                problems.UnionWith(items.SelectMany((item, i) => In(block.Cells.Select(cell => (sheet.Name, cell)), item, block.List + ".*.")
                    .Select(problem => problem with
                    {
                        At = CellAddress.Parse(problem.At).Offset(0, i % block.ItemsPerPage * block.RowsPerItem).ToString(),
                        Copy = items.Count > block.ItemsPerPage ? (i / block.ItemsPerPage) + 1 : null,
                    })));
            }
        }

        return problems;
    }

    private static IEnumerable<DrawProblem> In(IEnumerable<(string Sheet, CellLayout Cell)> cells, FormData data, string under)
    {
        Dictionary<string, (int Rows, string Sheet, string At)> lists = new(StringComparer.Ordinal);
        foreach ((string sheet, CellLayout cell) in cells.Where(cell => cell.Cell.Bind is not null))
        {
            string[] steps = cell.Bind!.Split('.');
            for (int i = 1; i < steps.Length; i++)
            {
                if (int.TryParse(steps[i], NumberStyles.None, CultureInfo.InvariantCulture, out int item))
                {
                    string list = string.Join('.', steps[..i]);
                    lists[list] = (Math.Max(lists.GetValueOrDefault(list).Rows, item + 1), sheet, cell.At);
                }
            }
        }

        return lists
            .Where(list => (data.Find(list.Key) as FormList)?.Items.Count > list.Value.Rows)
            .Select(list => new DrawProblem(DrawProblemKind.TooManyItems, list.Value.Sheet, list.Value.At, under + list.Key));
    }
}
