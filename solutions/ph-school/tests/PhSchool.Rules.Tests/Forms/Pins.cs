using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>
/// Fills a form with a sample in which every value is different, and says which value came out in which cell.
/// Rows that go on in the same way are one line.
/// </summary>
internal static partial class Pins
{
    /// <summary>Lines of a place and the path of the value in it, such as <c>Form!A13:A32</c> and <c>boys.0..19.lrn</c>.</summary>
    public static IReadOnlyList<(string Place, string Binding)> Of(BlankMap map, FormObject sample)
    {
        byte[] standIn = StandIn(map);
        BlankMap bare = map with { Blank = map.Blank with { Sha256 = Convert.ToHexString(SHA256.HashData(standIn)) }, Clear = [], Merge = [], Reviewed = [], Formulas = [] };
        (FormObject marked, List<string> paths) = Mark(sample);
        FilledBlank filled = BlankFiller.Fill(bare, standIn, marked);
        return Lines(WorkbookContents.Read(filled.Copies.Single()).Sheets.SelectMany(sheet => sheet.Cells.Select(cell => (sheet.Name, cell.Key, cell.Value.ToString()))), paths);
    }

    public static IReadOnlyList<(string Place, string Binding)> Of(FormLayout layout, FormObject sample)
    {
        (FormObject marked, List<string> paths) = Mark(sample);
        return Lines(FormDrawer.Draw(layout, marked).BoundCells.Where(cell => cell.Page == 1 && cell.Content is not EmptyContent)
            .Select(cell => (cell.Sheet, cell.At, cell.Content is TextContent text ? text.Value : "a total")), paths);
    }

    /// <summary>What is printed beside, above and below the first cell of a place, for a person to compare with the path.</summary>
    public static string Label(WorkbookContents blank, string place, Func<string, CellAddress, bool> isLeftOver)
    {
        string[] parts = place.Split('!');
        SheetContents sheet = blank.Sheet(parts[0])!;
        CellAddress at = CellAddress.Parse(parts[1].Split(':')[0]);
        ILookup<int, (CellRange Range, string Text)> rows = sheet.Cells
            .Where(cell => cell.Value.Text is { } text && text.Trim().Length > 0 && cell.Value.Formula is null && !isLeftOver(parts[0], cell.Key))
            .Select(cell => (Range: sheet.Merges.FirstOrDefault(merge => merge.From == cell.Key, new CellRange(cell.Key, cell.Key)), Text: Short(cell.Value.Text!)))
            .SelectMany(cell => Enumerable.Range(cell.Range.From.Row, cell.Range.To.Row - cell.Range.From.Row + 1).Select(row => (Row: row, Cell: cell)))
            .ToLookup(cell => cell.Row, cell => cell.Cell);
        string left = rows[at.Row].Where(cell => cell.Range.To.Column < at.Column).OrderByDescending(cell => cell.Range.To.Column).Select(cell => cell.Text).FirstOrDefault("");
        string Over(IEnumerable<int> from, int most) => string.Join(" / ", from
            .SelectMany(row => rows[row].Where(cell => cell.Range.From.Column <= at.Column && cell.Range.To.Column >= at.Column).Select(cell => cell.Text)).Distinct().Take(most));
        return $"left: {left} | above: {Over(Enumerable.Range(1, at.Row - 1).Reverse(), 3)} | here: {Over([at.Row], 1)} | below: {Over(Enumerable.Range(at.Row + 1, 2), 1)}";
    }

    private static string Short(string text)
    {
        string said = Spaces().Replace(text, " ").Trim();
        return said.Length > 48 ? said[..48] : said;
    }

    /// <summary>A workbook that prints only what the map says the blank prints, so that no official file is needed.</summary>
    private static byte[] StandIn(BlankMap map)
    {
        Dictionary<(string Sheet, string At), string> printed = map.Anchors.ToDictionary(anchor => (anchor.Sheet, anchor.At), anchor => anchor.Text);
        void Print(string sheet, CellLayout cell, int down, int item)
        {
            if ((cell.Printed ?? cell.Replaces) is string text)
            {
                printed[(sheet, CellAddress.Parse(cell.At).Offset(0, down).ToString())] = text == "#index" ? (item + 1).ToString(CultureInfo.InvariantCulture) : text;
            }
        }

        foreach (BlankSheet sheet in map.Sheets)
        {
            sheet.Cells.ToList().ForEach(cell => Print(sheet.Name, cell, 0, 0));
            foreach (BlockLayout block in sheet.Blocks)
            {
                Enumerable.Range(0, block.ItemsPerPage).ToList().ForEach(item => block.Cells.ToList().ForEach(cell => Print(sheet.Name, cell, item * block.RowsPerItem, item)));
            }
        }

        foreach (BlankRepeat repeat in map.Repeats)
        {
            repeat.Places.ToList().ForEach(place => repeat.Cells.ToList().ForEach(cell => Print(place.Sheet, cell, place.RowsDown, 0)));
        }

        PageSetup page = new(PaperSize.A4, PageOrientation.Portrait);
        SheetLayout[] sheets = [.. map.Sheets.Select(sheet => sheet.Name).Union(printed.Keys.Select(key => key.Sheet)).Select(name => new SheetLayout(name, page, Cells:
            [new CellLayout("XFD1", Text: "."), .. printed.Where(cell => cell.Key.Sheet == name).Select(cell => new CellLayout(cell.Key.At, Text: cell.Value))]))];
        return XlsxWriter.Write(FormDrawer.Draw(new FormLayout("stand-in", "Stand-in", map.Source, sheets), FormData.Object()).Workbook);
    }

    /// <summary>The sample with each value replaced by a number between brackets, and the path behind each number.</summary>
    private static (FormObject Marked, List<string> Paths) Mark(FormObject sample)
    {
        List<string> paths = [];
        FormData Replace(FormData data, string path)
        {
            switch (data)
            {
                case FormObject inner:
                    return FormData.Object([.. inner.Fields.Select(field => (field.Key, Replace(field.Value, path.Length == 0 ? field.Key : $"{path}.{field.Key}")))]);
                case FormList list:
                    return FormData.List([.. list.Items.Select((item, i) => Replace(item, $"{path}.{i}"))]);
                default:
                    paths.Add(path);
                    return FormData.Text($"<{paths.Count - 1}>");
            }
        }

        return ((FormObject)Replace(sample, ""), paths);
    }

    private static List<(string Place, string Binding)> Lines(IEnumerable<(string Sheet, CellAddress At, string Text)> cells, List<string> paths)
    {
        List<(string Place, string Binding)> lines = [];
        foreach (IGrouping<(string Sheet, int Column), (int Row, string Said)> column in cells
            .Select(cell => (cell.Sheet, cell.At, Said: Marker().Replace(cell.Text, match => "{" + paths[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)] + "}")))
            .Where(cell => cell.Said.Contains('{') || cell.Said == "a total")
            .GroupBy(cell => (cell.Sheet, cell.At.Column), cell => (cell.At.Row, cell.Said)))
        {
            (int Row, string Said)[] rows = [.. column.OrderBy(cell => cell.Row)];
            for (int start = 0; start < rows.Length;)
            {
                int end = start + 1;
                int counts = end < rows.Length ? CountingNumber(rows[start].Said, rows[end].Said) : -1;
                while (counts >= 0 && end < rows.Length && CountingNumber(rows[end - 1].Said, rows[end].Said) == counts && rows[end].Row - rows[end - 1].Row == rows[start + 1].Row - rows[start].Row)
                {
                    end++;
                }

                string at(int row) => new CellAddress(column.Key.Column, row).ToString();
                int step = end - start > 1 ? rows[start + 1].Row - rows[start].Row : 1;
                lines.Add((
                    $"{column.Key.Sheet}!{at(rows[start].Row)}" + (end - start == 1 ? "" : $":{at(rows[end - 1].Row)}") + (step == 1 ? "" : $" every {step} rows"),
                    rows[start].Said + (end - start == 1 ? "" : $" to {rows[end - 1].Said}")));
                start = end;
            }
        }

        return lines;
    }

    /// <summary>Which number is one higher in the second path, when the paths are the same but for that. Otherwise -1.</summary>
    private static int CountingNumber(string first, string second) => Array.FindIndex(Number().Matches(first).ToArray(), number =>
        $"{first[..number.Index]}.{int.Parse(number.Groups[1].Value, CultureInfo.InvariantCulture) + 1}{first[(number.Index + number.Length)..]}" == second);

    [GeneratedRegex(@"\.(\d+)")]
    private static partial Regex Number();

    [GeneratedRegex(@"<(\d+)>")]
    private static partial Regex Marker();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
