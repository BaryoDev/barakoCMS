using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Demo;

/// <summary>Turns a drawn form into rows of cells for an HTML table.</summary>
internal static class SheetViews
{
    public static SheetView Of(DrawnForm drawn) => All(drawn)[0];

    /// <summary>A long text goes on to another sheet.</summary>
    public static IReadOnlyList<SheetView> All(DrawnForm drawn) => [.. drawn.Workbook.Sheets.Select(sheet => View(drawn, sheet))];

    private static SheetView View(DrawnForm drawn, SheetModel sheet)
    {
        int columns = sheet.Rows.SelectMany(r => r.Cells).Max(c => c.At.Column);
        return new SheetView(
            drawn.Layout.Title,
            Say.Source(drawn.Layout.Source),
            drawn.Layout.ComparedWithOfficialBlank,
            [.. Enumerable.Range(1, columns).Select(c => sheet.Columns.FirstOrDefault(w => w.From <= c && c <= w.To)?.Width ?? 9)],
            [.. Enumerable.Range(1, sheet.Rows.Max(r => r.Number)).Select(n => Row(sheet, n, columns))],
            [
                .. drawn.Problems.Select(p => p.Kind switch
                {
                    DrawProblemKind.DoesNotFit => $"Box {p.At}: the text is too long for the box. Its end may not be shown.",
                    DrawProblemKind.NoBox => $"This layout has no box for {p.Path}.",
                    _ => $"Box {p.At} could not be filled.",
                }),
            ]);
    }

    private static SheetRow Row(SheetModel sheet, int number, int columns)
    {
        RowModel? row = sheet.Rows.FirstOrDefault(r => r.Number == number);
        List<SheetCell> cells = [];
        for (int column = 1; column <= columns; column++)
        {
            CellAddress at = new(column, number);
            if (sheet.IsCoveredByMerge(at))
            {
                continue;
            }

            CellModel? cell = row?.Cells.FirstOrDefault(c => c.At == at);
            CellRange? merge = sheet.MergeStartingAt(at);
            CellStyle style = cell?.Style ?? CellStyle.Plain;
            cells.Add(new SheetCell(
                cell?.DisplayText ?? "",
                merge?.Columns ?? 1,
                merge?.Rows ?? 1,
                style.Bold == true,
                style.Horizontal ?? HorizontalAlignment.Left,
                style.Border is not null and not BorderLine.None,
                style.Fill,
                style.FontSize,
                style.Sides == BorderSides.Bottom,
                style.Vertical == VerticalAlignment.Top));
        }

        return new SheetRow(row?.Height, cells);
    }
}
