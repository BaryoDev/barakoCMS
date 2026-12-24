using System.Globalization;
using System.Xml.Linq;

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>What a workbook holds, read as something a stranger sent.</summary>
public sealed record WorkbookContents(IReadOnlyList<SheetContents> Sheets)
{
    private IReadOnlyList<SheetEntry> Entries { get; init; } = [];

    public static WorkbookContents Read(byte[] file, WorkbookLimits? limits = null)
    {
        WorkbookPackage package = WorkbookPackage.Open(file, limits ?? WorkbookLimits.Default);
        WorkbookMap map = new(package);
        IReadOnlyList<string> strings = map.SharedStringsPart is string part ? ReadStrings(package.ReadXml(part)) : [];
        return new WorkbookContents([.. map.Sheets.Select(sheet => SheetReader.Read(sheet.Name, package.ReadXml(sheet.Part), strings))]) { Entries = map.Sheets };
    }

    /// <summary>The sheet of that name, or null.</summary>
    public SheetContents? Sheet(string name) =>
        Sheets.FirstOrDefault(sheet => string.Equals(sheet.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <param name="reference">A sheet name, or <c>#2</c> for the second sheet.</param>
    internal SheetContents Find(string reference) =>
        Sheet(Entries.FirstOrDefault(entry => entry.IsHidden && entry.Label == reference)?.Name ?? reference)
        ?? throw new WorkbookException($"The workbook has no sheet '{reference}'.");

    private static List<string> ReadStrings(XDocument document) =>
        [.. WorkbookMap.Children(document.Root, "si").Select(SheetReader.RichText)];
}

/// <summary>Cells that hold nothing are left out, whatever their style.</summary>
public sealed record SheetContents(
    string Name,
    IReadOnlyDictionary<CellAddress, CellValue> Cells,
    IReadOnlyList<CellRange> Merges,
    IReadOnlyList<ColumnWidth> Columns,
    double DefaultColumnWidth)
{
    public CellValue? this[string address] => Cells.GetValueOrDefault(CellAddress.Parse(address));

    /// <summary>The width of a column, 0 when it is hidden.</summary>
    public double WidthOf(int column)
    {
        foreach (ColumnWidth width in Columns)
        {
            if (width.From <= column && column <= width.To)
            {
                return width.Width;
            }
        }

        return DefaultColumnWidth;
    }
}

/// <summary>
/// A stored value: text or a number. A formula comes with the value that was last worked out for it.
/// TRUE, FALSE and errors such as #REF! are read as text.
/// </summary>
public sealed record CellValue(string? Text, double? Number, string? Formula)
{
    public override string ToString() => Text ?? Number?.ToString("G15", CultureInfo.InvariantCulture) ?? "";
}

internal static class SheetReader
{
    private const double StandardWidth = 8.43;

    // The format allows four: a formula, a value, a text and extensions.
    private const int MostPartsOfACell = 8;

    public static SheetContents Read(string name, XDocument document, IReadOnlyList<string> strings)
    {
        XElement? root = document.Root;
        Dictionary<CellAddress, CellValue> cells = [];
        foreach ((CellAddress at, XElement cell) in Cells(root))
        {
            if (ReadValue(cell, at, strings) is CellValue value)
            {
                cells[at] = value;
            }
        }

        string? standard = (string?)WorkbookMap.Children(root, "sheetFormatPr").FirstOrDefault()?.Attribute("defaultColWidth");
        return new SheetContents(name, cells, Merges(root), Columns(root), standard is null ? StandardWidth : Real(standard, "a column width"));
    }

    private static List<ColumnWidth> Columns(XElement? root)
    {
        List<ColumnWidth> columns = [];
        bool[] taken = new bool[CellAddress.MaxColumn + 1];
        foreach (XElement column in WorkbookMap.Children(WorkbookMap.Children(root, "cols").FirstOrDefault(), "col"))
        {
            int from = Whole(column, "min");
            int to = Whole(column, "max");
            if (from < 1 || to < from || to > CellAddress.MaxColumn || taken.AsSpan(from, to - from + 1).Contains(true))
            {
                throw new WorkbookException("A sheet sets a column that does not exist, or one column twice.");
            }

            taken.AsSpan(from, to - from + 1).Fill(true);
            bool hidden = (string?)column.Attribute("hidden") is "1" or "true";
            if (hidden || column.Attribute("width") is not null)
            {
                columns.Add(new ColumnWidth(from, to, hidden ? 0 : Real((string?)column.Attribute("width"), "a column width")));
            }
        }

        return columns;
    }

    /// <summary>Rows and cells may leave out their address, and then follow the one before.</summary>
    public static IEnumerable<(CellAddress At, XElement Cell)> Cells(XElement? root)
    {
        int row = 0;
        foreach (XElement line in WorkbookMap.Children(WorkbookMap.Children(root, "sheetData").FirstOrDefault(), "row"))
        {
            row = line.Attribute("r") is null ? row + 1 : Whole(line, "r");
            int column = 0;
            foreach (XElement cell in WorkbookMap.Children(line, "c"))
            {
                string? written = (string?)cell.Attribute("r");
                if (written is null ? row is < 1 or > CellAddress.MaxRow || column >= CellAddress.MaxColumn : !CellAddress.TryParse(written, out _))
                {
                    throw new WorkbookException("A sheet has a cell with an address that does not exist.");
                }

                if (cell.Elements().Skip(MostPartsOfACell).Any())
                {
                    throw new WorkbookException("A sheet has a cell with more in it than a cell has.");
                }

                CellAddress at = written is null ? new CellAddress(column + 1, row) : CellAddress.Parse(written);
                column = at.Column;
                yield return (at, cell);
            }
        }
    }

    public static List<CellRange> Merges(XElement? root)
    {
        List<CellRange> merges = [];
        foreach (XElement merge in WorkbookMap.Children(WorkbookMap.Children(root, "mergeCells").FirstOrDefault(), "mergeCell"))
        {
            if (!CellRange.TryParse((string?)merge.Attribute("ref"), out CellRange range))
            {
                throw new WorkbookException("A sheet has a merged range that does not exist.");
            }

            merges.Add(range);
        }

        return merges;
    }

    /// <summary>The text of plain and styled runs, without the pronunciation notes that may follow them.</summary>
    public static string RichText(XElement holder) => PlainText(string.Concat(holder.Elements()
        .Where(element => element.Name.LocalName is "t" or "r")
        .SelectMany(element => element.Name.LocalName == "t" ? [element] : WorkbookMap.Children(element, "t"))
        .Select(text => text.Value)));

    private static string PlainText(string stored)
    {
        string text = SpreadsheetText.Decode(stored);
        SpreadsheetText.CheckLength(text, "a cell in the file");
        return text;
    }

    private static CellValue? ReadValue(XElement cell, CellAddress at, IReadOnlyList<string> strings)
    {
        XElement? formula = WorkbookMap.Children(cell, "f").FirstOrDefault();
        string? raw = WorkbookMap.Children(cell, "v").FirstOrDefault()?.Value;
        string? text = null;
        double? number = null;
        switch ((string?)cell.Attribute("t"))
        {
            case "s" when raw is not null:
                bool known = int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < strings.Count;
                text = known ? strings[index] : throw new WorkbookException($"Cell {at} points to text that is not in the file.");
                break;
            case "inlineStr":
                text = WorkbookMap.Children(cell, "is").Select(RichText).FirstOrDefault();
                break;
            case "b" when raw is not null:
                text = raw == "1" ? "TRUE" : "FALSE";
                break;
            case "str" or "e" or "d" when raw is not null:
                text = PlainText(raw);
                break;
            case null or "n" when !string.IsNullOrWhiteSpace(raw):
                number = Real(raw, $"cell {at}");
                break;
        }

        text = text is "" ? null : text;
        return text is null && number is null && formula is null ? null : new CellValue(text, number, formula?.Value);
    }

    public static int Whole(XElement element, string attribute) =>
        int.TryParse((string?)element.Attribute(attribute), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            ? value
            : throw new WorkbookException($"A sheet has a '{attribute}' that is not a whole number.");

    private static double Real(string? text, string what) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
            ? value
            : throw new WorkbookException($"A sheet has a number for {what} that is not a number.");
}
