#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Forms;

/// <summary>Draws one sheet of a layout, page under page.</summary>
internal sealed class SheetDrawing
{
    private readonly FormLayout _layout;
    private readonly SheetLayout _sheet;
    private readonly CellEvaluator _values;
    private readonly List<BoundCell> _bound;
    private readonly Dictionary<string, IReadOnlyList<FormData>> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<int, RowLayout> _rowLayouts;
    private readonly SortedDictionary<int, (double? Height, SortedDictionary<int, CellModel> Cells)> _rows = [];
    private readonly List<CellRange> _merges = [];
    private readonly List<int> _breaks = [];
    private readonly int _pages;
    private int _nextRow = 1;

    public SheetDrawing(FormLayout layout, SheetLayout sheet, FormData data, List<BoundCell> bound, Action<DrawProblem> report)
    {
        _layout = layout;
        _sheet = sheet;
        _bound = bound;
        _values = new CellEvaluator(sheet, data, _items, report);
        _rowLayouts = sheet.Rows.ToDictionary(row => row.Row);
        _pages = 1;
        foreach (BlockLayout block in sheet.Blocks)
        {
            IReadOnlyList<FormData> items = _values.ListFor(block);
            _items[block.Name] = items;
            _pages = Math.Max(_pages, (items.Count + block.ItemsPerPage - 1) / block.ItemsPerPage);
        }
    }

    public SheetModel Draw()
    {
        for (int page = 0; page < _pages; page++)
        {
            DrawPage(page);
            if (page < _pages - 1)
            {
                _breaks.Add(_nextRow - 1);
            }
        }

        List<ColumnWidth> columns = [];
        foreach (ColumnLayout column in _sheet.Columns)
        {
            FormLayoutGeometry.TryParseColumns(column.Columns, out (int From, int To) range);
            columns.Add(new ColumnWidth(range.From, range.To, column.Width));
        }

        List<RowModel> rows = [.. _rows.Select(row => new RowModel(row.Key, row.Value.Height, [.. row.Value.Cells.Values]))];
        return new SheetModel(_sheet.Name, _sheet.Page, [.. columns.OrderBy(column => column.From)], rows, _merges, _breaks)
        {
            DefaultRowHeight = _sheet.DefaultRowHeight,
        };
    }

    private void DrawPage(int page)
    {
        int[] drawnRows = PlaceRows(page);
        PageContext here = new(page, _pages, drawnRows);
        DrawRanges(here, _sheet.StyledRanges, 0);
        DrawCells(here, _sheet.Cells, 0, scope: null);
        DrawMerges(here, _sheet.Merges, 0);
        foreach (BlockLayout block in _sheet.Blocks)
        {
            IReadOnlyList<FormData> items = _items[block.Name];
            for (int slot = 0; slot < block.ItemsPerPage; slot++)
            {
                int index = (page * block.ItemsPerPage) + slot;
                int down = slot * block.RowsPerItem;
                if (drawnRows[block.FirstRow + down] == 0)
                {
                    continue;
                }

                DrawRanges(here, block.StyledRanges, down);
                DrawCells(here, block.Cells, down, new ItemScope(index < items.Count ? items[index] : null, index));
                DrawMerges(here, block.Merges, down);
            }
        }
    }

    /// <summary>The drawn row for each row of the page, or 0 for a row this page leaves out.</summary>
    private int[] PlaceRows(int page)
    {
        int[] drawn = new int[FormLayoutGeometry.PageRows(_sheet) + 1];
        for (int row = 1; row < drawn.Length; row++)
        {
            _rowLayouts.TryGetValue(row, out RowLayout? described);
            if (FormLayoutGeometry.BlockAt(_sheet, row) is BlockLayout block)
            {
                int index = (page * block.ItemsPerPage) + ((row - block.FirstRow) / block.RowsPerItem);
                if (!block.KeepEmptyRows && index >= _items[block.Name].Count)
                {
                    continue;
                }

                int rowOfFirstItem = block.FirstRow + ((row - block.FirstRow) % block.RowsPerItem);
                described ??= _rowLayouts.GetValueOrDefault(rowOfFirstItem);
            }
            else if (described is not null && !FormLayoutGeometry.IsOn(described.On, page, _pages))
            {
                continue;
            }

            drawn[row] = _nextRow++;
            _rows[drawn[row]] = (described?.Height, []);
        }

        return drawn;
    }

    private void DrawRanges(PageContext page, IReadOnlyList<StyledRange> ranges, int down)
    {
        foreach (StyledRange range in ranges)
        {
            CellStyle style = StyleOf(range.Style);
            foreach (CellAddress cell in CellRange.Parse(range.Range).Cells())
            {
                Put(page, cell.Offset(0, down), content: null, style);
            }
        }
    }

    private void DrawCells(PageContext page, IReadOnlyList<CellLayout> cells, int down, ItemScope? scope)
    {
        foreach (CellLayout cell in cells)
        {
            if (!FormLayoutGeometry.IsOn(cell.On, page.Page, page.Pages))
            {
                continue;
            }

            CellAddress first = CellAddress.Parse(cell.At);
            CellStyle style = StyleOf(cell.Style);
            for (int i = 0; i < cell.Across; i++)
            {
                CellAddress at = first.Offset(i, down);
                CellContent content = _values.Evaluate(new CellPlace(cell, at, i, scope, page));
                CellAddress? drawnAt = Put(page, at, content, style);
                bool isBound = cell.Bind is not null || cell.Template is not null || cell.Total is not null;
                if (isBound && drawnAt is CellAddress place)
                {
                    _bound.Add(new BoundCell(_sheet.Name, page.Page + 1, at, place, content));
                }
            }
        }
    }

    private void DrawMerges(PageContext page, IReadOnlyList<string> merges, int down)
    {
        foreach (string text in merges)
        {
            CellRange merge = CellRange.Parse(text);
            if (page.DrawnRows[merge.From.Row + down] == 0)
            {
                continue;
            }

            CellAddress from = new(merge.From.Column, page.DrawnRows[merge.From.Row + down]);
            _merges.Add(new CellRange(from, new CellAddress(merge.To.Column, page.DrawnRows[merge.To.Row + down])));
            if (!_rows[from.Row].Cells.TryGetValue(from.Column, out CellModel? anchor))
            {
                continue;
            }

            // A spreadsheet draws the border of a merged range from each cell under it, not from the first.
            foreach (CellAddress cell in merge.Cells().Skip(1))
            {
                Put(page, cell.Offset(0, down), content: null, anchor.Style);
            }
        }
    }

    /// <summary>Null when the row is not on this page.</summary>
    private CellAddress? Put(PageContext page, CellAddress at, CellContent? content, CellStyle style)
    {
        int row = page.DrawnRows[at.Row];
        if (row == 0)
        {
            return null;
        }

        CellAddress drawnAt = new(at.Column, row);
        SortedDictionary<int, CellModel> cells = _rows[row].Cells;
        CellModel before = cells.GetValueOrDefault(at.Column) ?? new CellModel(drawnAt, CellContent.Empty, CellStyle.Plain);
        cells[at.Column] = before with { Content = content ?? before.Content, Style = before.Style.Under(style) };
        return drawnAt;
    }

    private CellStyle StyleOf(string? names) =>
        FormLayoutGeometry.StyleNames(names).Aggregate(CellStyle.Plain, (style, name) => style.Under(_layout.Styles[name]));
}

/// <param name="Page">Counted from 0.</param>
internal sealed record PageContext(int Page, int Pages, int[] DrawnRows);

/// <summary>The item a block row is drawn for. <c>Item</c> is null on an unused row.</summary>
internal sealed record ItemScope(FormData? Item, int Index);

/// <summary>One cell about to be written.</summary>
/// <param name="At">The address in the layout, which differs from the one the cell gives for a later item or column.</param>
/// <param name="Across">Counted from 0.</param>
internal sealed record CellPlace(CellLayout Cell, CellAddress At, int Across, ItemScope? Scope, PageContext Page);
