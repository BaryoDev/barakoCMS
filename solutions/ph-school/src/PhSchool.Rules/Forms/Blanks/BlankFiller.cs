using System.Globalization;
using System.Security.Cryptography;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Forms.Blanks;

/// <param name="Copies">
/// One filled workbook, or several when a list has more learners than the blank has rows.
/// </param>
/// <param name="Problems">What was missing, left out or does not fit. It names places and paths, never a value.</param>
/// <param name="IsTheMappedBlank">
/// False when the file is another version of the blank, accepted because its printed text is where the map expects it.
/// </param>
public sealed record FilledBlank(IReadOnlyList<byte[]> Copies, IReadOnlyList<DrawProblem> Problems, bool IsTheMappedBlank);

public static class BlankFiller
{
    /// <exception cref="WorkbookException">The file is not the blank the map was made for, or it is not blank.</exception>
    public static FilledBlank Fill(BlankMap map, byte[] blank, FormData data)
    {
        WorkbookContents contents = WorkbookContents.Read(blank);
        bool known = string.Equals(Convert.ToHexString(SHA256.HashData(blank)), map.Blank.Sha256, StringComparison.OrdinalIgnoreCase);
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
        CheckEmpty(contents, values);
        List<byte[]> copies = [];
        for (int page = 1; page <= form.BoundCells.Select(cell => cell.Page).DefaultIfEmpty(1).Max(); page++)
        {
            CellFill[] fills = [.. values.Where(cell => cell.Page == page).Select(cell => CellFill.At(cell.Sheet, cell.At, cell.Content))];
            copies.Add(TemplateFiller.Fill(blank, fills).File);
        }

        return new FilledBlank(copies, problems, known);
    }

    private static void CheckAnchors(BlankMap map, WorkbookContents contents)
    {
        string[] missing = [.. map.Anchors
            .Where(anchor => Words(contents.Sheet(anchor.Sheet)?[anchor.At]?.Text) != Words(anchor.Text))
            .Select(anchor => $"{anchor.Sheet}!{anchor.At}")];
        if (missing.Length > 0)
        {
            throw new WorkbookException(
                $"This is not the {map.Form} blank the map was made for, and its printed text differs at {string.Join(", ", missing.Take(10))}.");
        }
    }

    /// <summary>A mapped cell that already holds something is a form somebody filled, or a version laid out another way.</summary>
    private static void CheckEmpty(WorkbookContents contents, List<BoundCell> values)
    {
        string[] taken = [.. values
            .Where(cell => contents.Sheet(cell.Sheet)?.Cells.ContainsKey(cell.At) == true)
            .Select(cell => $"{cell.Sheet}!{cell.At}")
            .Distinct()];
        if (taken.Length > 0)
        {
            throw new WorkbookException($"The blank is not blank. It already has something at {string.Join(", ", taken.Take(10))}.");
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
        Dictionary<string, (int Rows, string Sheet, string At)> lists = new(StringComparer.Ordinal);
        foreach (SheetLayout sheet in layout.Sheets)
        {
            foreach (CellLayout cell in sheet.Cells.Where(cell => cell.Bind is not null))
            {
                string[] steps = cell.Bind!.Split('.');
                for (int i = 1; i < steps.Length; i++)
                {
                    if (int.TryParse(steps[i], NumberStyles.None, CultureInfo.InvariantCulture, out int item))
                    {
                        string list = string.Join('.', steps[..i]);
                        int rows = lists.TryGetValue(list, out (int Rows, string Sheet, string At) known) ? known.Rows : 0;
                        lists[list] = (Math.Max(rows, item + 1), sheet.Name, cell.At);
                    }
                }
            }
        }

        return lists
            .Where(list => (data.Find(list.Key) as FormList)?.Items.Count > list.Value.Rows)
            .Select(list => new DrawProblem(DrawProblemKind.TooManyItems, list.Value.Sheet, list.Value.At, list.Key));
    }

    private static string Words(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
