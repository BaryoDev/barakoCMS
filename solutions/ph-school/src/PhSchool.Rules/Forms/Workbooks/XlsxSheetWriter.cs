using System.Xml;

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>Writes one worksheet. The order of the elements is fixed by the format.</summary>
internal sealed class XlsxSheetWriter(XmlWriter xml, SheetModel sheet, XlsxStyles styles)
{
    // The width of a digit of the default font at 96 dots per inch, the unit a column width counts in. Excel
    // rounds it to 7 and LibreOffice does not, and the wider one keeps the last column on the page in both.
    private const double PixelsPerCharacter = 7.42;
    private const double PixelsPerInch = 96;
    private const double DefaultColumnWidth = 9.140625;

    public void Write()
    {
        Start("worksheet");
        bool fits = sheet.Page.FitToWidth && sheet.PageBreaksAfterRows.Count == 0;
        if (fits)
        {
            Start("sheetPr");
            Element("pageSetUpPr", ("fitToPage", "1"));
            xml.WriteEndElement();
        }

        Start("sheetViews");
        Element("sheetView", ("showGridLines", "0"), ("workbookViewId", "0"));
        xml.WriteEndElement();
        if (sheet.DefaultRowHeight is double height)
        {
            Element("sheetFormatPr", ("defaultRowHeight", XlsxWriter.Text(height)), ("customHeight", "1"));
        }

        WriteColumns();
        WriteRows();
        WriteMerges();
        WritePage(fits);
        WriteBreaks();
        xml.WriteEndElement();
    }

    private void Start(string name) => xml.WriteStartElement(name, XlsxWriter.Main);

    private void Element(string name, params ReadOnlySpan<(string Name, string Value)> attributes)
    {
        Start(name);
        foreach ((string attribute, string value) in attributes)
        {
            xml.WriteAttributeString(attribute, value);
        }

        xml.WriteEndElement();
    }

    private void WriteColumns()
    {
        if (sheet.Columns.Count == 0)
        {
            return;
        }

        Start("cols");
        int last = 0;
        foreach (ColumnWidth column in sheet.Columns)
        {
            if (column.From <= last)
            {
                throw new WorkbookException($"Sheet '{sheet.Name}' gives column {CellAddress.ColumnName(column.From)} two widths.");
            }

            last = column.To;
            Element(
                "col",
                ("min", XlsxWriter.Text(column.From)),
                ("max", XlsxWriter.Text(column.To)),
                ("width", XlsxWriter.Text(column.Width)),
                ("customWidth", "1"));
        }

        xml.WriteEndElement();
    }

    private void WriteRows()
    {
        Start("sheetData");
        foreach (RowModel row in sheet.Rows)
        {
            Start("row");
            xml.WriteAttributeString("r", XlsxWriter.Text(row.Number));
            if (row.Height is double height)
            {
                xml.WriteAttributeString("ht", XlsxWriter.Text(height));
                xml.WriteAttributeString("customHeight", "1");
            }

            foreach (CellModel cell in row.Cells)
            {
                WriteCell(cell);
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    private void WriteCell(CellModel cell)
    {
        CellContent content = SpreadsheetText.Storable(cell.Content);
        Start("c");
        xml.WriteAttributeString("r", cell.At.ToString());
        int style = styles.IndexOf(cell.Style, content);
        if (style > 0)
        {
            xml.WriteAttributeString("s", XlsxWriter.Text(style));
        }

        if (content is NumberContent number)
        {
            xml.WriteElementString("v", XlsxWriter.Main, SpreadsheetText.Number(number.Value));
        }
        else if (content is TextContent text)
        {
            SpreadsheetText.CheckLength(text.Value, $"{sheet.Name}!{cell.At}");
            xml.WriteAttributeString("t", "inlineStr");
            Start("is");
            Start("t");
            xml.WriteAttributeString("xml", "space", null, "preserve");
            xml.WriteString(SpreadsheetText.Encode(text.Value));
            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    private void WriteMerges()
    {
        if (sheet.Merges.Count == 0)
        {
            return;
        }

        Start("mergeCells");
        xml.WriteAttributeString("count", XlsxWriter.Text(sheet.Merges.Count));
        foreach (CellRange merge in sheet.Merges)
        {
            Element("mergeCell", ("ref", merge.ToString()));
        }

        xml.WriteEndElement();
    }

    private void WritePage(bool fits)
    {
        PageSetup page = sheet.Page;
        if (page.CentreHorizontally)
        {
            Element("printOptions", ("horizontalCentered", "1"));
        }

        Element(
            "pageMargins",
            ("left", XlsxWriter.Text(page.Margins.Left)),
            ("right", XlsxWriter.Text(page.Margins.Right)),
            ("top", XlsxWriter.Text(page.Margins.Top)),
            ("bottom", XlsxWriter.Text(page.Margins.Bottom)),
            ("header", XlsxWriter.Text(page.Margins.Header)),
            ("footer", XlsxWriter.Text(page.Margins.Footer)));
        string orientation = page.Orientation == PageOrientation.Landscape ? "landscape" : "portrait";
        string paper = XlsxWriter.Text(Paper(page.Paper).Code);
        if (fits)
        {
            Element("pageSetup", ("paperSize", paper), ("fitToWidth", "1"), ("fitToHeight", "0"), ("orientation", orientation));
            return;
        }

        // Excel ignores page breaks on a sheet that is set to fit, so a form of several pages gets the scale that fits instead.
        int scale = page.FitToWidth ? ScaleToWidth() : page.Scale ?? 100;
        Element("pageSetup", ("paperSize", paper), ("scale", XlsxWriter.Text(scale)), ("orientation", orientation));
    }

    private int ScaleToWidth()
    {
        int lastColumn = Math.Max(
            sheet.Columns.Count == 0 ? 1 : sheet.Columns[^1].To,
            sheet.Rows.SelectMany(row => row.Cells).Select(cell => cell.At.Column).DefaultIfEmpty(1).Max());
        double characters = 0;
        for (int column = 1; column <= lastColumn; column++)
        {
            characters += sheet.Columns.FirstOrDefault(c => c.From <= column && column <= c.To)?.Width ?? DefaultColumnWidth;
        }

        (_, double width, double height) = Paper(sheet.Page.Paper);
        double paper = sheet.Page.Orientation == PageOrientation.Landscape ? height : width;
        double printable = paper - sheet.Page.Margins.Left - sheet.Page.Margins.Right;
        double drawn = characters * PixelsPerCharacter / PixelsPerInch;
        return drawn <= printable ? 100 : Math.Max(10, (int)(printable / drawn * 100));
    }

    private static (int Code, double Width, double Height) Paper(PaperSize paper) => paper switch
    {
        PaperSize.Letter => (1, 8.5, 11),
        PaperSize.Legal => (5, 8.5, 14),
        PaperSize.A3 => (8, 11.69, 16.54),
        PaperSize.A4 => (9, 8.27, 11.69),
        PaperSize.Folio => (14, 8.5, 13),
        _ => throw new WorkbookException("This paper size is not known."),
    };

    private void WriteBreaks()
    {
        if (sheet.PageBreaksAfterRows.Count == 0)
        {
            return;
        }

        string count = XlsxWriter.Text(sheet.PageBreaksAfterRows.Count);
        Start("rowBreaks");
        xml.WriteAttributeString("count", count);
        xml.WriteAttributeString("manualBreakCount", count);
        foreach (int row in sheet.PageBreaksAfterRows)
        {
            Element("brk", ("id", XlsxWriter.Text(row)), ("max", "16383"), ("man", "1"));
        }

        xml.WriteEndElement();
    }
}
