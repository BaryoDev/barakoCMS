using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Demo;

/// <summary>
/// Draws a filled workbook from the file itself, so the page shows what the visitor gets. Only words, merges
/// and column widths are read. What was added is marked.
/// </summary>
internal static class BlankPreview
{
    private const string Added = "#ffe98a";
    private const double SmallPrint = 9;

    public static int Boxes(WorkbookContents blank, byte[] copy) => NewBoxes(blank, WorkbookContents.Read(copy)).Count();

    public static IReadOnlyList<SheetView> Draw(WorkbookContents blank, byte[] copy)
    {
        WorkbookContents filled = WorkbookContents.Read(copy);
        ILookup<string, CellAddress> added = NewBoxes(blank, filled).ToLookup(cell => cell.Sheet, cell => cell.At);
        return [.. filled.Sheets.Where(s => added.Contains(s.Name)).Select(s => Sheet(s, [.. added[s.Name]]))];
    }

    /// <summary>Boxes with something new in them. A box the filler emptied is not one.</summary>
    private static IEnumerable<(string Sheet, CellAddress At)> NewBoxes(WorkbookContents blank, WorkbookContents filled) =>
        WorkbookComparer.Compare(blank, filled)
            .Where(d => d.At is not null && filled.Sheet(d.Sheet)?[d.At] is not null)
            .Select(d => (d.Sheet, CellAddress.Parse(d.At!)));

    private static SheetView Sheet(SheetContents sheet, HashSet<CellAddress> added)
    {
        int columns = sheet.Cells.Keys.Max(at => at.Column);
        int lastRow = sheet.Cells.Keys.Max(at => at.Row);
        columns = Math.Max(columns, sheet.Merges.Where(m => m.From.Row <= lastRow).Select(m => m.To.Column).DefaultIfEmpty(1).Max());
        Dictionary<CellAddress, CellRange> merges = sheet.Merges.ToDictionary(m => m.From);
        HashSet<CellAddress> covered = [.. sheet.Merges.SelectMany(Cells)];
        return new SheetView(
            sheet.Name,
            "",
            true,
            [.. Enumerable.Range(1, columns).Select(sheet.WidthOf)],
            [.. Enumerable.Range(1, lastRow).Select(row => new SheetRow(null, Row(sheet, row, columns, merges, covered, added)))],
            []);
    }

    private static List<SheetCell> Row(
        SheetContents sheet, int row, int columns, Dictionary<CellAddress, CellRange> merges, HashSet<CellAddress> covered, HashSet<CellAddress> added)
    {
        List<SheetCell> cells = [];
        for (int column = 1; column <= columns;)
        {
            CellAddress at = new(column, row);
            if (merges.TryGetValue(at, out CellRange merge))
            {
                cells.Add(Cell(sheet, at, merge.Columns, merge.Rows, added));
                column += merge.Columns;
                continue;
            }

            if (covered.Contains(at))
            {
                column++;
                continue;
            }

            // Text runs over the empty cells beside it, as it does in Excel. Empty cells become one. A box that was
            // filled runs only as far as its text, or the cells beside it would look filled too.
            int span = 1;
            double needs = added.Contains(at) ? sheet.Cells[at].ToString()!.Length : double.MaxValue;
            double wide = sheet.WidthOf(column);
            while (wide < needs && column + span <= columns && IsFree(new CellAddress(column + span, row)))
            {
                wide += sheet.WidthOf(column + span);
                span++;
            }

            cells.Add(Cell(sheet, at, span, 1, added));
            column += span;
        }

        return cells;

        bool IsFree(CellAddress next) => !covered.Contains(next) && !sheet.Cells.ContainsKey(next);
    }

    private static SheetCell Cell(SheetContents sheet, CellAddress at, int columns, int rows, HashSet<CellAddress> added)
    {
        bool isAdded = added.Contains(at);
        return new SheetCell(
            sheet.Cells.GetValueOrDefault(at)?.ToString() ?? "",
            columns,
            rows,
            isAdded,
            HorizontalAlignment.Left,
            isAdded,
            isAdded ? Added : null,
            SmallPrint);
    }

    private static IEnumerable<CellAddress> Cells(CellRange range) =>
        from row in Enumerable.Range(range.From.Row, range.Rows)
        from column in Enumerable.Range(range.From.Column, range.Columns)
        select new CellAddress(column, row);
}
