namespace PhSchool.Rules.Forms;

/// <summary>Questions about a layout that both the check and the drawing ask.</summary>
internal static class FormLayoutGeometry
{
    /// <summary>The rows of one page. Text that is not an address is skipped here and reported by the check.</summary>
    public static int PageRows(SheetLayout sheet)
    {
        if (sheet.PageRows is int rows)
        {
            return rows;
        }

        int last = 1;
        foreach (CellLayout cell in sheet.Cells)
        {
            if (CellAddress.TryParse(cell.At, out CellAddress at))
            {
                last = Math.Max(last, at.Row);
            }
        }

        foreach (string text in sheet.Merges.Concat(sheet.StyledRanges.Select(range => range.Range)))
        {
            if (CellRange.TryParse(text, out CellRange range))
            {
                last = Math.Max(last, range.To.Row);
            }
        }

        last = sheet.Rows.Aggregate(last, (most, row) => Math.Max(most, row.Row));
        return sheet.Blocks.Aggregate(last, (most, block) => Math.Max(most, block.LastRow));
    }

    public static BlockLayout? BlockAt(SheetLayout sheet, int row) =>
        sheet.Blocks.FirstOrDefault(block => row >= block.FirstRow && row <= block.LastRow);

    public static bool MayShareAPage(PagePart a, PagePart b) => (a, b) is not
        ((PagePart.First, PagePart.Continued) or (PagePart.Continued, PagePart.First)
        or (PagePart.Last, PagePart.BeforeLast) or (PagePart.BeforeLast, PagePart.Last));

    public static bool IsOn(PagePart part, int page, int pages) => part switch
    {
        PagePart.First => page == 0,
        PagePart.Continued => page > 0,
        PagePart.Last => page == pages - 1,
        PagePart.BeforeLast => page < pages - 1,
        _ => true,
    };

    public static string[] StyleNames(string? names) =>
        (names ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public static bool TryParseColumns(string text, out (int From, int To) columns)
    {
        columns = default;
        string[] ends = text.Split(':');
        if (ends.Length > 2
            || !CellAddress.TryParseColumn(ends[0], out int from)
            || !CellAddress.TryParseColumn(ends[^1], out int to)
            || to < from)
        {
            return false;
        }

        columns = (from, to);
        return true;
    }

    public static bool HasContentUnder(CellLayout cell, CellRange merge)
    {
        if (cell is { Text: null, Bind: null, Template: null, Total: null }
            || !CellAddress.TryParse(cell.At, out CellAddress at))
        {
            return false;
        }

        for (int i = 0; i < cell.Across && at.Column + i <= merge.To.Column; i++)
        {
            CellAddress here = at.Offset(i, 0);
            if (merge.Contains(here) && here != merge.From)
            {
                return true;
            }
        }

        return false;
    }
}
