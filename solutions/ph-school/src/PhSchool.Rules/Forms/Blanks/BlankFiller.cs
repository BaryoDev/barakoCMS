using System.Globalization;
using System.Security.Cryptography;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Forms.Blanks;

/// <param name="Copies">
/// One filled workbook, or several when a list has more learners than the blank has rows.
/// </param>
/// <param name="Problems">What was missing, left out or does not fit. It names places and paths, never a value.</param>
/// <param name="Changed">
/// Where the copy is not as the official form has it: cells that were made one to have room for a value, and
/// values written shorter than the form asks for.
/// </param>
/// <param name="IsTheMappedBlank">
/// False when the file is another version of the blank, accepted because its printed text is where the map expects it.
/// </param>
public sealed record FilledBlank(IReadOnlyList<byte[]> Copies, IReadOnlyList<DrawProblem> Problems, IReadOnlyList<ChangedCells> Changed, bool IsTheMappedBlank);

public static class BlankFiller
{
    /// <exception cref="WorkbookException">The file is not the blank the map was made for, or it is not blank.</exception>
    public static FilledBlank Fill(BlankMap map, byte[] blank, FormData data)
    {
        WorkbookContents contents = WorkbookContents.Read(blank);
        bool known = string.Equals(Convert.ToHexString(SHA256.HashData(blank)), map.Blank.Sha256, StringComparison.OrdinalIgnoreCase);
        FillOptions options = new()
        {
            Clear = [.. map.Clear.Select(cells => new CellsToClear(cells.Sheet, CellRange.Parse(cells.Range)))],
            Merge = [.. map.Merge.Select(rows => new RowsToMerge(rows.Sheet, CellRange.Parse(rows.Range)))],
            StripPersonalProperties = true,
        };
        if (!known)
        {
            CheckAnchors(map, contents);
        }

        List<DrawProblem> problems = [];
        Dictionary<string, int> counts = CountItems(map, data, problems);
        FormLayout layout = map.ToLayout(item => item.Item < counts[item.List]);
        DrawnForm form = FormDrawer.Draw(layout, data);
        problems.AddRange(form.Problems);
        problems.AddRange(ItemsWithoutARow(layout, data));

        // Nothing is written for a blank value, so whatever the blank prints there stays.
        List<BoundCell> values = [.. form.BoundCells.Where(cell => cell.Content is not EmptyContent)];
        CheckEmpty(layout, contents, values);
        if (!known)
        {
            CheckNothingElseIsLeft(map, TemplateFiller.Fill(blank, [], options).File);
        }

        List<byte[]> copies = [];
        IReadOnlyList<RowsToMerge> merged = [];
        for (int page = 1; page <= form.BoundCells.Select(cell => cell.Page).DefaultIfEmpty(1).Max(); page++)
        {
            CellFill[] fills = [.. values.Where(cell => cell.Page == page).Select(cell => CellFill.At(cell.Sheet, cell.At, cell.Content))];
            FilledTemplate copy = TemplateFiller.Fill(blank, fills, options);
            CheckCleared(options.Clear, copy.File);
            copies.Add(copy.File);
            merged = copy.Merged;
        }

        ChangedCells[] changed =
        [
            .. map.Merge.Where(rows => merged.Any(row => row.Sheet == rows.Sheet && row.Range.Intersects(CellRange.Parse(rows.Range)))),
            .. map.Shorten.Where(cells => values.Any(value => value.Sheet == cells.Sheet && CellRange.Parse(cells.Range).Contains(value.At))),
        ];
        return new FilledBlank(copies, problems, changed, known);
    }

    private static void CheckAnchors(BlankMap map, WorkbookContents contents)
    {
        string[] missing = [.. map.Anchors
            .Where(anchor => BlankMap.Words(contents.Sheet(anchor.Sheet)?[anchor.At]?.Text) != BlankMap.Words(anchor.Text))
            .Select(anchor => $"{anchor.Sheet}!{anchor.At}")];
        if (missing.Length > 0)
        {
            throw new WorkbookException(
                $"This is not the {map.Form} blank the map was made for, and its printed text differs at {string.Join(", ", missing.Take(10))}.");
        }
    }

    /// <summary>A mapped cell that already holds something is a form somebody filled, or a version laid out another way.</summary>
    private static void CheckEmpty(FormLayout layout, WorkbookContents contents, List<BoundCell> values)
    {
        Dictionary<(string Sheet, CellAddress At), string> printed = Printed(layout);
        string[] taken = [.. values
            .Where(cell => BlankMap.Words(contents.Sheet(cell.Sheet)?.Cells.GetValueOrDefault(cell.At) is CellValue value ? value.ToString() + value.Formula : null)
                != BlankMap.Words(printed.GetValueOrDefault((cell.Sheet, cell.At))))
            .Select(cell => $"{cell.Sheet}!{cell.At}")
            .Distinct()];
        if (taken.Length > 0)
        {
            throw new WorkbookException($"The blank is not blank. It already has something at {string.Join(", ", taken.Take(10))}.");
        }
    }

    /// <summary>What the blank has to have in the cells that are not empty in it.</summary>
    private static Dictionary<(string Sheet, CellAddress At), string> Printed(FormLayout layout)
    {
        Dictionary<(string Sheet, CellAddress At), string> printed = [];
        foreach (SheetLayout sheet in layout.Sheets)
        {
            foreach (CellLayout cell in sheet.Cells.Where(cell => (cell.Printed ?? cell.Replaces) is not null))
            {
                printed[(sheet.Name, CellAddress.Parse(cell.At))] = (cell.Printed ?? cell.Replaces)!;
            }

            foreach (BlockLayout block in sheet.Blocks)
            {
                foreach (CellLayout cell in block.Cells.Where(cell => (cell.Printed ?? cell.Replaces) is not null))
                {
                    for (int item = 0; item < block.ItemsPerPage; item++)
                    {
                        string text = cell.Replaces == "#index" ? (item + 1).ToString(CultureInfo.InvariantCulture) : (cell.Printed ?? cell.Replaces)!;
                        printed[(sheet.Name, CellAddress.Parse(cell.At).Offset(0, item * block.RowsPerItem))] = text;
                    }
                }
            }
        }

        return printed;
    }

    /// <summary>In another version of the blank, what somebody left may be in other cells than the map lists.</summary>
    private static void CheckNothingElseIsLeft(BlankMap map, byte[] emptied)
    {
        IReadOnlyList<BlankFinding> left = map.NotReviewed(BlankScan.Read(emptied));
        if (left.Count > 0)
        {
            throw new WorkbookException(
                $"This version of the {map.Form} blank holds things nobody has looked at yet: {string.Join(", ", left.Take(10))}.");
        }
    }

    private static void CheckCleared(IReadOnlyList<CellsToClear> cleared, byte[] copy)
    {
        if (cleared.Count == 0)
        {
            return;
        }

        WorkbookContents contents = WorkbookContents.Read(copy);
        foreach (CellsToClear cells in cleared)
        {
            if (contents.Find(cells.Sheet).Cells.Keys.Any(cells.Range.Contains))
            {
                throw new WorkbookException($"{cells.Sheet}!{cells.Range} still holds something that was left in the blank, so no copy is made.");
            }
        }
    }

    private static Dictionary<string, int> CountItems(BlankMap map, FormData data, List<DrawProblem> problems)
    {
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        foreach (IGrouping<string, BlankRepeat> repeats in map.Repeats.GroupBy(repeat => repeat.List))
        {
            BlankPlace[] places = [.. repeats.SelectMany(repeat => repeat.Places)];
            FormData? found = data.Find(repeats.Key);
            int count = (found as FormList)?.Items.Count ?? 0;
            counts[repeats.Key] = count;
            DrawProblemKind? problem = found switch
            {
                null => DrawProblemKind.MissingPath,
                FormList or FormBlank => null,
                _ => DrawProblemKind.WrongShape,
            };
            if (problem is DrawProblemKind kind)
            {
                problems.Add(new DrawProblem(kind, places[0].Sheet, repeats.Key, repeats.Key));
            }
        }

        return counts;
    }

    /// <summary>Lists longer than the rows the blank prints for them, such as a sixth school year where five fit.</summary>
    private static IEnumerable<DrawProblem> ItemsWithoutARow(FormLayout layout, FormData data)
    {
        HashSet<DrawProblem> problems = [.. ItemsWithoutARow(layout.Sheets.SelectMany(sheet => sheet.Cells.Select(cell => (sheet.Name, cell))), data, "")];
        foreach (SheetLayout sheet in layout.Sheets)
        {
            foreach (BlockLayout block in sheet.Blocks)
            {
                IReadOnlyList<FormData> items = (data.Find(block.List) as FormList)?.Items ?? [];
                problems.UnionWith(items.SelectMany(item => ItemsWithoutARow(block.Cells.Select(cell => (sheet.Name, cell)), item, block.List + ".*.")));
            }
        }

        return problems;
    }

    private static IEnumerable<DrawProblem> ItemsWithoutARow(IEnumerable<(string Sheet, CellLayout Cell)> cells, FormData data, string under)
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
