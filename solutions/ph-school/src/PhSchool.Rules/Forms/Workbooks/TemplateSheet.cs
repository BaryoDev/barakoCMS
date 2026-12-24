using System.Globalization;
using System.Xml.Linq;

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>One sheet of a template while it is being filled.</summary>
internal sealed class TemplateSheet
{
    // The order of the parts of a sheet is fixed.
    private static readonly string[] BeforeMerges =
        ["sheetData", "sheetCalcPr", "sheetProtection", "protectedRanges", "scenarios", "autoFilter", "sortState", "dataConsolidate", "customSheetViews"];

    private readonly string _name;
    private readonly XElement _root;
    private readonly XNamespace _ns;
    private readonly XElement _data;
    private readonly SortedDictionary<int, XElement> _rows = [];
    private readonly Dictionary<int, SortedDictionary<int, XElement>> _cells = [];
    private readonly List<CellRange> _merges;

    private bool _rowsHaveNumbers;

    /// <summary>Ranges one formula fills together. Only the first cell shows that it holds a formula.</summary>
    private readonly List<CellRange> _formulaRanges = [];

    /// <summary>How many cells follow each shared formula, which is written out in the first of them only.</summary>
    private readonly Dictionary<string, int> _sharedBy = new(StringComparer.Ordinal);

    public TemplateSheet(string name, XDocument document)
    {
        _name = name;
        Document = document;
        _root = document.Root!;
        _ns = _root.Name.Namespace;
        _data = WorkbookMap.Children(_root, "sheetData").FirstOrDefault()
            ?? throw new WorkbookException($"Sheet '{name}' has no cells part.");
        _merges = SheetReader.Merges(_root);
        foreach ((CellAddress at, XElement cell) in SheetReader.Cells(_root))
        {
            CellsOf(at.Row)[at.Column] = cell;
            XElement? formula = Formula(cell);
            string? kind = (string?)formula?.Attribute("t");
            if (kind is "array" or "dataTable" && CellRange.TryParse((string?)formula!.Attribute("ref"), out CellRange range))
            {
                _formulaRanges.Add(range);
            }
            else if (kind == "shared")
            {
                string id = (string?)formula!.Attribute("si") ?? "";
                _sharedBy[id] = _sharedBy.GetValueOrDefault(id) + 1;
            }
        }

        int row = 0;
        foreach (XElement line in WorkbookMap.Children(_data, "row"))
        {
            row = line.Attribute("r") is null ? row + 1 : SheetReader.Whole(line, "r");
            _rows[row] = line;
        }
    }

    public XDocument Document { get; }

    /// <summary>The cell to fill for a range: the cell itself, or the first cell of a merged range.</summary>
    public CellAddress? SingleCell(CellRange range) =>
        range.IsSingleCell || _merges.Contains(range) ? range.From : null;

    /// <summary>True when the cell held a formula, whether it was kept or replaced.</summary>
    public bool Set(CellAddress at, CellContent content, FormulaCells formulas)
    {
        string where = $"{_name}!{at}";
        foreach (CellRange merge in _merges)
        {
            if (merge.Contains(at) && merge.From != at)
            {
                throw new WorkbookException($"{where} is hidden under the merged range {merge}. Fill {merge.From}.");
            }
        }

        XElement? cell = CellsOf(at.Row).GetValueOrDefault(at.Column);
        XElement? formula = cell is null ? null : Formula(cell);
        bool othersNeedIt = _formulaRanges.Any(range => range.Contains(at) && !range.IsSingleCell) || IsSharedByOthers(formula);
        bool hasFormula = othersNeedIt || formula is not null;
        if (hasFormula && formulas == FormulaCells.Keep)
        {
            return true;
        }

        if (hasFormula && formulas == FormulaCells.Refuse)
        {
            throw new WorkbookException($"{where} holds a formula.");
        }

        if (othersNeedIt)
        {
            throw new WorkbookException($"{where} belongs to a formula that several cells share, so it cannot be replaced alone.");
        }

        if (cell is null && content is EmptyContent)
        {
            return false;
        }

        Write(cell ?? Insert(at), SpreadsheetText.Storable(content), where);
        return hasFormula;
    }

    /// <summary>Empties the cells that hold a value and no formula. Returns the shared texts they pointed to.</summary>
    public IReadOnlyList<int> ClearValues(CellRange range)
    {
        List<int> texts = [];
        foreach ((int row, SortedDictionary<int, XElement> cells) in _cells)
        {
            foreach ((int column, XElement cell) in cells)
            {
                if (range.Contains(new CellAddress(column, row)) && Formula(cell) is null)
                {
                    texts.AddRange(SharedText(cell));
                    Write(cell, CellContent.Empty, _name);
                }
            }
        }

        return texts;
    }

    /// <summary>Takes out the links on the cells. Returns the ids of the ones that lead out of the file.</summary>
    public IReadOnlySet<string> RemoveLinks(CellRange range)
    {
        HashSet<string> ids = [];
        foreach (XElement links in WorkbookMap.Children(_root, "hyperlinks").ToList())
        {
            ILookup<bool, XElement> inside = links.Elements().ToLookup(link =>
                CellRange.TryParse((string?)link.Attribute("ref"), out CellRange cells) && cells.Intersects(range));
            ids.UnionWith(inside[true].Attributes().Where(attribute => attribute.Name.LocalName == "id").Select(id => id.Value));
            if (inside[true].Any())
            {
                links.ReplaceNodes(inside[false].ToArray());
            }

            if (!links.HasElements)
            {
                links.Remove();
            }
        }

        return ids;
    }

    /// <summary>
    /// Makes one cell of each row of the range. Returns the rows that were not one cell yet. A row that would
    /// hide something is refused.
    /// </summary>
    public IReadOnlyList<CellRange> MergeRows(CellRange range)
    {
        List<CellRange> added = [];
        for (int number = range.From.Row; number <= range.To.Row; number++)
        {
            CellRange row = new(new CellAddress(range.From.Column, number), new CellAddress(range.To.Column, number));
            if (_merges.Contains(row))
            {
                continue;
            }

            bool hides = CellsOf(number).Any(cell => cell.Key > row.From.Column && cell.Key <= row.To.Column && HoldsSomething(cell.Value));
            if (row.IsSingleCell || hides || _merges.Exists(row.Intersects) || _formulaRanges.Exists(row.Intersects))
            {
                throw new WorkbookException($"{_name}!{row} cannot be made one cell.");
            }

            added.Add(row);
        }

        if (added.Count > 0)
        {
            _merges.AddRange(added);
            XElement list = MergeList();
            list.Add(added.Select(row => new XElement(_ns + "mergeCell", new XAttribute("ref", row.ToString()))));
            list.SetAttributeValue("count", _merges.Count.ToString(CultureInfo.InvariantCulture));
        }

        return added;
    }

    /// <summary>The shared texts the cells of this sheet point to.</summary>
    public IEnumerable<int> SharedTexts() => _cells.Values.SelectMany(row => row.Values).SelectMany(SharedText);

    /// <summary>True when the sheet has a formula.</summary>
    public bool ClearFormulaResults()
    {
        bool any = false;
        foreach (XElement cell in _cells.Values.SelectMany(row => row.Values).Where(cell => Formula(cell) is not null))
        {
            WorkbookMap.Children(cell, "v").ToList().ForEach(result => result.Remove());
            cell.SetAttributeValue("t", null);
            any = true;
        }

        return any;
    }

    private SortedDictionary<int, XElement> CellsOf(int row)
    {
        if (!_cells.TryGetValue(row, out SortedDictionary<int, XElement>? cells))
        {
            cells = [];
            _cells[row] = cells;
        }

        return cells;
    }

    private bool IsSharedByOthers(XElement? formula) =>
        (string?)formula?.Attribute("t") == "shared"
        && formula!.Value.Length > 0
        && _sharedBy.GetValueOrDefault((string?)formula.Attribute("si") ?? "") > 1;

    private static IEnumerable<int> SharedText(XElement cell) =>
        (string?)cell.Attribute("t") == "s"
        && int.TryParse(WorkbookMap.Children(cell, "v").FirstOrDefault()?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            ? [index]
            : [];

    private static bool HoldsSomething(XElement cell) =>
        cell.Elements().Any(element => element.Name.LocalName == "f" || (element.Name.LocalName is "v" or "is" && element.Value.Length > 0));

    private XElement MergeList()
    {
        if (WorkbookMap.Children(_root, "mergeCells").FirstOrDefault() is XElement known)
        {
            return known;
        }

        XElement list = new(_ns + "mergeCells");
        _root.Elements().Last(element => BeforeMerges.Contains(element.Name.LocalName)).AddAfterSelf(list);
        return list;
    }

    private static XElement? Formula(XElement cell) => WorkbookMap.Children(cell, "f").FirstOrDefault();

    private void Write(XElement cell, CellContent content, string where)
    {
        foreach (XElement old in cell.Elements().Where(element => element.Name.LocalName is "f" or "v" or "is").ToList())
        {
            old.Remove();
        }

        // t is the type of the old value. cm and vm point to notes about it, such as a linked data type.
        cell.SetAttributeValue("t", null);
        cell.SetAttributeValue("cm", null);
        cell.SetAttributeValue("vm", null);
        if (content is NumberContent number)
        {
            cell.AddFirst(new XElement(_ns + "v", SpreadsheetText.Number(number.Value)));
        }
        else if (content is TextContent text)
        {
            SpreadsheetText.CheckLength(text.Value, where);
            cell.SetAttributeValue("t", "inlineStr");
            cell.AddFirst(new XElement(
                _ns + "is",
                new XElement(_ns + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), SpreadsheetText.Encode(text.Value))));
        }
    }

    private XElement Insert(CellAddress at)
    {
        XElement row = RowFor(at.Row);
        XElement cell = new(_ns + "c", new XAttribute("r", at.ToString()));
        string? style = (string?)row.Attribute("customFormat") is "1" or "true"
            ? (string?)row.Attribute("s")
            : ColumnStyle(at.Column);
        cell.SetAttributeValue("s", style);

        // A cell without an address takes the one after its neighbour, so it would move when a cell is put before it.
        SortedDictionary<int, XElement> cells = CellsOf(at.Row);
        foreach ((int column, XElement other) in cells)
        {
            other.SetAttributeValue("r", new CellAddress(column, at.Row).ToString());
        }

        XElement? next = cells.FirstOrDefault(other => other.Key > at.Column).Value;
        if (next is null)
        {
            row.Add(cell);
        }
        else
        {
            next.AddBeforeSelf(cell);
        }

        // spans says which columns the row uses. It is optional, and wrong once a cell is added outside it.
        string[] spans = ((string?)row.Attribute("spans"))?.Split(':') ?? [];
        bool inside = spans.Length == 2
            && int.TryParse(spans[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first) && first <= at.Column
            && int.TryParse(spans[1], NumberStyles.None, CultureInfo.InvariantCulture, out int last) && at.Column <= last;
        if (!inside)
        {
            row.SetAttributeValue("spans", null);
        }

        cells[at.Column] = cell;
        WidenDimension(at);
        return cell;
    }

    private XElement RowFor(int number)
    {
        if (_rows.TryGetValue(number, out XElement? row))
        {
            return row;
        }

        if (!_rowsHaveNumbers)
        {
            foreach ((int known, XElement line) in _rows)
            {
                line.SetAttributeValue("r", known.ToString(CultureInfo.InvariantCulture));
            }

            _rowsHaveNumbers = true;
        }

        row = new XElement(_ns + "row", new XAttribute("r", number.ToString(CultureInfo.InvariantCulture)));
        XElement? next = _rows.Where(other => other.Key > number).Select(other => other.Value).FirstOrDefault();
        if (next is null)
        {
            _data.Add(row);
        }
        else
        {
            next.AddBeforeSelf(row);
        }

        _rows[number] = row;
        return row;
    }

    private string? ColumnStyle(int column)
    {
        XElement? columns = WorkbookMap.Children(_root, "cols").FirstOrDefault();
        return (string?)WorkbookMap.Children(columns, "col")
            .FirstOrDefault(col => SheetReader.Whole(col, "min") <= column && column <= SheetReader.Whole(col, "max"))
            ?.Attribute("style");
    }

    private void WidenDimension(CellAddress at)
    {
        XAttribute? used = WorkbookMap.Children(_root, "dimension").FirstOrDefault()?.Attribute("ref");
        if (used is null || !CellRange.TryParse(used.Value, out CellRange range) || range.Contains(at))
        {
            return;
        }

        CellAddress from = new(Math.Min(range.From.Column, at.Column), Math.Min(range.From.Row, at.Row));
        CellAddress to = new(Math.Max(range.To.Column, at.Column), Math.Max(range.To.Row, at.Row));
        used.Value = new CellRange(from, to).ToString();
    }
}
