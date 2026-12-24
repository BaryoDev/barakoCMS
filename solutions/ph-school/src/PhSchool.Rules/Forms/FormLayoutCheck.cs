using System.Globalization;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Forms;

/// <summary>Finds mistakes in a layout before anything is drawn with it.</summary>
internal sealed class FormLayoutCheck(FormLayout layout)
{
    private readonly List<string> _problems = [];
    private string _where = "";

    public IReadOnlyList<string> Run()
    {
        if (string.IsNullOrWhiteSpace(layout.Id))
        {
            _problems.Add("The layout needs an id.");
        }

        if (layout.Sheets.Count == 0)
        {
            _problems.Add("The layout has no sheets.");
        }

        foreach ((string name, CellStyle style) in layout.Styles)
        {
            CheckStyle(name, style);
        }

        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (SheetLayout sheet in layout.Sheets)
        {
            _where = sheet.Name;
            if (SheetNames.Problem(sheet.Name) is string problem)
            {
                _problems.Add(problem);
            }

            Require(names.Add(sheet.Name), "two sheets have this name");
            CheckSheet(sheet);
        }

        return _problems;
    }

    private void Require(bool ok, string problem)
    {
        if (!ok)
        {
            _problems.Add($"{_where}: {problem}.");
        }
    }

    private void CheckStyle(string name, CellStyle style)
    {
        _where = $"Style '{name}'";
        Require(name.Length > 0 && !name.Contains(' '), "a style name is one word");
        Require(style.FontSize is null or (>= 1 and <= 409), "the font size is 1 to 409");
        Require(style.Decimals is null or (>= 0 and <= 10), "the decimals are 0 to 10");
        Require(
            style.Fill is null || (style.Fill.Length == 7 && style.Fill[0] == '#' && style.Fill.Skip(1).All(char.IsAsciiHexDigit)),
            "a fill is written #RRGGBB");
    }

    private void CheckSheet(SheetLayout sheet)
    {
        Require(sheet.PageRows is null or >= 1, "a page has at least one row");
        Require(sheet.Page.Scale is null or (>= 10 and <= 400), "the scale is 10 to 400");
        List<(int From, int To)> widths = [];
        foreach (ColumnLayout column in sheet.Columns)
        {
            bool parsed = FormLayoutGeometry.TryParseColumns(column.Columns, out (int From, int To) range);
            Require(parsed, $"'{column.Columns}' is not a column or a range of columns");
            Require(!parsed || !widths.Any(other => other.From <= range.To && range.From <= other.To), $"{column.Columns} gives a column two widths");
            widths.Add(range);
            Require(column.Width is >= 0 and <= 255, $"the width of {column.Columns} is not 0 to 255");
        }

        if (!CheckBlocks(sheet))
        {
            return;
        }

        CheckRows(sheet);
        CheckCells(sheet.Cells, sheet, block: null);
        CheckRanges(sheet.Merges, sheet.StyledRanges, sheet, block: null);
        CheckPageMerges(sheet);
        foreach (BlockLayout block in sheet.Blocks)
        {
            CheckCells(block.Cells, sheet, block);
            CheckRanges(block.Merges, block.StyledRanges, sheet, block);
        }
    }

    /// <summary>False when a block is too broken for the checks that need its rows.</summary>
    private bool CheckBlocks(SheetLayout sheet)
    {
        int before = _problems.Count;
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (BlockLayout block in sheet.Blocks)
        {
            Require(names.Add(block.Name), $"two blocks are named '{block.Name}'");
            Require(
                block is { FirstRow: >= 1, ItemsPerPage: >= 1, RowsPerItem: >= 1 }
                    && block.FirstRow + ((long)block.ItemsPerPage * block.RowsPerItem) - 1 <= CellAddress.MaxRow,
                $"block '{block.Name}' needs a first row, items per page and rows per item of at least 1");
        }

        if (_problems.Count > before)
        {
            return false;
        }

        List<BlockLayout> ordered = [.. sheet.Blocks.OrderBy(block => block.FirstRow)];
        for (int i = 1; i < ordered.Count; i++)
        {
            Require(
                ordered[i].FirstRow > ordered[i - 1].LastRow,
                $"blocks '{ordered[i - 1].Name}' and '{ordered[i].Name}' share rows");
        }

        return true;
    }

    private void CheckRows(SheetLayout sheet)
    {
        int pageRows = FormLayoutGeometry.PageRows(sheet);
        Require(pageRows <= CellAddress.MaxRow, "the page is too long");
        Require(sheet.Blocks.All(block => block.LastRow <= pageRows), "a block ends below the last row of the page");
        HashSet<int> seen = [];
        foreach (RowLayout row in sheet.Rows)
        {
            Require(row.Row >= 1 && row.Row <= pageRows, $"row {row.Row} is not on the page");
            Require(seen.Add(row.Row), $"row {row.Row} is described twice");
            Require(row.Height is null or (>= 0 and <= 409), $"the height of row {row.Row} is not 0 to 409");
            Require(
                row.On == PagePart.Every || FormLayoutGeometry.BlockAt(sheet, row.Row) is null,
                $"row {row.Row} is in a block, so it is on every page");
        }
    }

    private void CheckCells(IReadOnlyList<CellLayout> cells, SheetLayout sheet, BlockLayout? block)
    {
        Dictionary<CellAddress, List<PagePart>> taken = [];
        foreach (CellLayout cell in cells)
        {
            if (!CellAddress.TryParse(cell.At, out CellAddress at))
            {
                Require(false, $"'{cell.At}' is not a cell address");
                continue;
            }

            if (block is null && FormLayoutGeometry.BlockAt(sheet, at.Row) is { KeepEmptyRows: true } beside)
            {
                CheckBeside(cell, at, beside);
            }
            else
            {
                CheckPlace(at, at, sheet, block, cell.At);
            }

            CheckContent(cell, sheet);
            CheckStyleNames(cell.Style, cell.At);
            bool fits = cell.Across >= 1 && at.Column + (long)cell.Across - 1 <= CellAddress.MaxColumn;
            Require(fits, $"{cell.At} goes across a number of columns that does not fit");
            for (int i = 0; fits && i < cell.Across; i++)
            {
                List<PagePart> pages = taken.TryGetValue(at.Offset(i, 0), out List<PagePart>? found) ? found : [];
                Require(!pages.Any(other => FormLayoutGeometry.MayShareAPage(other, cell.On)), $"{at.Offset(i, 0)} is described twice for the same page");
                pages.Add(cell.On);
                taken[at.Offset(i, 0)] = pages;
            }
        }
    }

    private void CheckContent(CellLayout cell, SheetLayout sheet)
    {
        int contents = (cell.Text is null ? 0 : 1) + (cell.Bind is null ? 0 : 1)
            + (cell.Template is null ? 0 : 1) + (cell.Total is null ? 0 : 1);
        Require(contents <= 1, $"{cell.At} has more than one of text, bind, template and total");
        Require(cell.Text is null || cell.Text.Length <= SpreadsheetText.MaxLength, $"{cell.At} has more text than a cell holds");
        Require(cell.Bind is null || cell.Bind.Length > 0, $"{cell.At} has an empty binding");
        Require(
            cell.Template is null || TemplateText.Split(cell.Template) is not null,
            $"{cell.At} has a brace that is not closed or not opened");
        if (cell.DateFormat is string format)
        {
            Require(IsDateFormat(format), $"{cell.At} has a date format that does not work");
        }

        if (cell.Total is TotalLayout total)
        {
            Require(total.Blocks.Count > 0, $"{cell.At} has a total of no block");
            foreach (string name in total.Blocks.Where(name => sheet.Blocks.All(block => block.Name != name)))
            {
                Require(false, $"{cell.At} has a total of block '{name}', which is not on this sheet");
            }
        }
    }

    private static bool IsDateFormat(string format)
    {
        try
        {
            return new DateOnly(2000, 1, 31).ToString(format, CultureInfo.InvariantCulture).Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void CheckStyleNames(string? names, string at)
    {
        foreach (string name in FormLayoutGeometry.StyleNames(names).Where(name => !layout.Styles.ContainsKey(name)))
        {
            Require(false, $"{at} uses style '{name}', which the layout does not have");
        }
    }

    private void CheckPlace(CellAddress from, CellAddress to, SheetLayout sheet, BlockLayout? block, string what)
    {
        if (block is not null)
        {
            Require(
                from.Row >= block.FirstRow && to.Row < block.FirstRow + block.RowsPerItem,
                $"{what} is outside the first item of block '{block.Name}'");
            return;
        }

        Require(
            sheet.Blocks.All(other => to.Row < other.FirstRow || from.Row > other.LastRow),
            $"{what} is in the rows of a block, so it belongs in the block");
        Require(to.Row <= FormLayoutGeometry.PageRows(sheet), $"{what} is below the last row of the page");
    }

    /// <summary>A block whose rows always stay may have fixed cells next to it, such as a summary beside a list of learners.</summary>
    private void CheckBeside(CellLayout cell, CellAddress at, BlockLayout block)
    {
        CellAddress inFirstItem = at.Offset(0, block.FirstRow + ((at.Row - block.FirstRow) % block.RowsPerItem) - at.Row);
        IEnumerable<CellRange> taken = block.Cells
            .Where(other => CellAddress.TryParse(other.At, out _))
            .Select(other => Wide(CellAddress.Parse(other.At), other.Across))
            .Concat(block.Merges.Where(merge => CellRange.TryParse(merge, out _)).Select(CellRange.Parse));
        CellRange place = Wide(inFirstItem, cell.Across);
        Require(!taken.Any(place.Intersects), $"{cell.At} is where block '{block.Name}' puts its items");
    }

    private static CellRange Wide(CellAddress first, int across) =>
        new(first, new CellAddress((int)Math.Clamp(first.Column + (long)across - 1, first.Column, CellAddress.MaxColumn), first.Row));

    private void CheckRanges(IReadOnlyList<string> merges, IReadOnlyList<StyledRange> styled, SheetLayout sheet, BlockLayout? block)
    {
        List<CellRange> seen = [];
        foreach (string text in merges)
        {
            if (!CellRange.TryParse(text, out CellRange merge) || merge.IsSingleCell)
            {
                Require(false, $"'{text}' is not a range to merge");
                continue;
            }

            CheckPlace(merge.From, merge.To, sheet, block, text);
            Require(!seen.Any(merge.Intersects), $"{text} overlaps another merge");
            seen.Add(merge);
            Require(
                !(block?.Cells ?? sheet.Cells).Any(cell => FormLayoutGeometry.HasContentUnder(cell, merge)),
                $"{text} would hide a cell that has a value");
        }

        foreach (StyledRange range in styled)
        {
            CheckStyleNames(range.Style, range.Range);
            bool parsed = CellRange.TryParse(range.Range, out CellRange cells);
            Require(parsed, $"'{range.Range}' is not a cell range");
            if (parsed)
            {
                CheckPlace(cells.From, cells.To, sheet, block, range.Range);
            }
        }
    }

    private void CheckPageMerges(SheetLayout sheet)
    {
        Dictionary<int, PagePart> parts = [];
        foreach (RowLayout row in sheet.Rows)
        {
            parts[row.Row] = row.On;
        }

        foreach (string text in sheet.Merges)
        {
            if (CellRange.TryParse(text, out CellRange merge) && merge.To.Row <= FormLayoutGeometry.PageRows(sheet))
            {
                int kinds = Enumerable.Range(merge.From.Row, merge.Rows).Select(row => parts.GetValueOrDefault(row)).Distinct().Count();
                Require(kinds == 1, $"{text} joins rows that are not on the same pages");
            }
        }
    }
}
