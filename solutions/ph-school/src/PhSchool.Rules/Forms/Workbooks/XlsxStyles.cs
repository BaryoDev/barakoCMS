using System.Xml;

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>Collects the styles a workbook uses, each written once, in the order they are first met.</summary>
internal sealed class XlsxStyles
{
    private const string DefaultFont = "Arial";
    private const double DefaultSize = 10;
    private const int GeneralFormat = 0;
    private const int TextFormat = 49;
    private const int FirstCustomFormat = 164;

    // Older versions of Excel show ##### for longer text in a cell with the text format.
    private const int LongestTextFormat = 255;

    private readonly List<Font> _fonts = [new(DefaultFont, DefaultSize, false, false, false)];
    private readonly List<string?> _fills = [null, "gray125"];
    private readonly List<Border> _borders = [new(BorderLine.None, BorderSides.None)];
    private readonly List<string> _formats = [];
    private readonly List<Format> _cells = [new(0, 0, 0, 0, false, null, null, false, false, false)];

    private sealed record Font(string Name, double Size, bool Bold, bool Italic, bool Underline);

    private sealed record Border(BorderLine Line, BorderSides Sides);

    private sealed record Format(
        int Number,
        int Font,
        int Fill,
        int Border,
        bool QuotePrefix,
        HorizontalAlignment? Horizontal,
        VerticalAlignment? Vertical,
        bool Wrap,
        bool Shrink,
        bool VerticalText);

    public int IndexOf(CellStyle style, CellContent content)
    {
        bool hasBorder = style.Border is not (null or BorderLine.None);
        Border border = hasBorder ? new(style.Border!.Value, style.Sides ?? BorderSides.All) : _borders[0];
        string? fill = style.Fill is null ? null : "FF" + style.Fill.TrimStart('#').ToUpperInvariant();
        return Index(_cells, new Format(
            NumberFormatOf(style, content),
            Index(_fonts, new Font(
                style.FontName ?? DefaultFont,
                style.FontSize ?? DefaultSize,
                style.Bold == true,
                style.Italic == true,
                style.Underline == true)),
            Index(_fills, fill),
            Index(_borders, border),
            content is TextContent { Value: ['=' or '+' or '-' or '@', ..] },
            style.Horizontal,
            style.Vertical,
            style.Wrap == true,
            style.ShrinkToFit == true,
            style.VerticalText == true));
    }

    public void Write(XmlWriter xml)
    {
        xml.WriteStartElement("styleSheet", XlsxWriter.Main);
        if (_formats.Count > 0)
        {
            WriteAll(xml, "numFmts", _formats, WriteNumberFormat);
        }

        WriteAll(xml, "fonts", _fonts, (x, font) => WriteFont(x, font));
        WriteAll(xml, "fills", _fills, (x, fill) => WriteFill(x, fill));
        WriteAll(xml, "borders", _borders, (x, border) => WriteBorder(x, border));
        WriteAll(xml, "cellStyleXfs", _cells.Take(1).ToList(), (x, format) => WriteFormat(x, format, isCell: false));
        WriteAll(xml, "cellXfs", _cells, (x, format) => WriteFormat(x, format, isCell: true));
        xml.WriteStartElement("cellStyles", XlsxWriter.Main);
        xml.WriteAttributeString("count", "1");
        Element(xml, "cellStyle", ("name", "Normal"), ("xfId", "0"), ("builtinId", "0"));
        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    private static int Index<T>(List<T> known, T item)
    {
        int index = known.IndexOf(item);
        if (index < 0)
        {
            index = known.Count;
            known.Add(item);
        }

        return index;
    }

    private int NumberFormatOf(CellStyle style, CellContent content)
    {
        if (content is TextContent text)
        {
            return text.Value.Length <= LongestTextFormat ? TextFormat : GeneralFormat;
        }

        return style.NumberFormat is string format ? FirstCustomFormat + Index(_formats, format) : GeneralFormat;
    }

    private static void WriteAll<T>(XmlWriter xml, string name, List<T> items, Action<XmlWriter, T> write)
    {
        xml.WriteStartElement(name, XlsxWriter.Main);
        xml.WriteAttributeString("count", XlsxWriter.Text(items.Count));
        foreach (T item in items)
        {
            write(xml, item);
        }

        xml.WriteEndElement();
    }

    private static void Element(XmlWriter xml, string name, params ReadOnlySpan<(string Name, string Value)> attributes)
    {
        xml.WriteStartElement(name, XlsxWriter.Main);
        foreach ((string attribute, string value) in attributes)
        {
            xml.WriteAttributeString(attribute, value);
        }

        xml.WriteEndElement();
    }

    private void WriteNumberFormat(XmlWriter xml, string format) =>
        Element(xml, "numFmt", ("numFmtId", XlsxWriter.Text(FirstCustomFormat + _formats.IndexOf(format))), ("formatCode", format));

    private static void WriteFont(XmlWriter xml, Font font)
    {
        xml.WriteStartElement("font", XlsxWriter.Main);
        if (font.Bold)
        {
            Element(xml, "b");
        }

        if (font.Italic)
        {
            Element(xml, "i");
        }

        if (font.Underline)
        {
            Element(xml, "u");
        }

        Element(xml, "sz", ("val", XlsxWriter.Text(font.Size)));
        Element(xml, "name", ("val", font.Name));
        xml.WriteEndElement();
    }

    private static void WriteFill(XmlWriter xml, string? fill)
    {
        xml.WriteStartElement("fill", XlsxWriter.Main);
        xml.WriteStartElement("patternFill", XlsxWriter.Main);
        xml.WriteAttributeString("patternType", fill switch { null => "none", "gray125" => fill, _ => "solid" });
        if (fill is not (null or "gray125"))
        {
            Element(xml, "fgColor", ("rgb", fill));
        }

        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    private static void WriteBorder(XmlWriter xml, Border border)
    {
        void Side(string name, BorderSides side)
        {
            if ((border.Sides & side) == 0)
            {
                Element(xml, name);
                return;
            }

            xml.WriteStartElement(name, XlsxWriter.Main);
            xml.WriteAttributeString("style", LineName(border.Line));
            Element(xml, "color", ("auto", "1"));
            xml.WriteEndElement();
        }

        xml.WriteStartElement("border", XlsxWriter.Main);
        Side("left", BorderSides.Left);
        Side("right", BorderSides.Right);
        Side("top", BorderSides.Top);
        Side("bottom", BorderSides.Bottom);
        xml.WriteEndElement();
    }

    private static string LineName(BorderLine line) => line switch
    {
        BorderLine.Hair => "hair",
        BorderLine.Medium => "medium",
        BorderLine.Thick => "thick",
        BorderLine.Double => "double",
        _ => "thin",
    };

    private static void WriteFormat(XmlWriter xml, Format format, bool isCell)
    {
        xml.WriteStartElement("xf", XlsxWriter.Main);
        xml.WriteAttributeString("numFmtId", XlsxWriter.Text(format.Number));
        xml.WriteAttributeString("fontId", XlsxWriter.Text(format.Font));
        xml.WriteAttributeString("fillId", XlsxWriter.Text(format.Fill));
        xml.WriteAttributeString("borderId", XlsxWriter.Text(format.Border));
        if (isCell)
        {
            xml.WriteAttributeString("xfId", "0");
            WriteFlag(xml, "quotePrefix", format.QuotePrefix);
            WriteFlag(xml, "applyNumberFormat", format.Number != GeneralFormat);
            WriteFlag(xml, "applyFont", format.Font > 0);
            WriteFlag(xml, "applyFill", format.Fill > 0);
            WriteFlag(xml, "applyBorder", format.Border > 0);
        }

        if (format is not { Horizontal: null, Vertical: null, Wrap: false, Shrink: false, VerticalText: false })
        {
            WriteFlag(xml, "applyAlignment", isCell);
            WriteAlignment(xml, format);
        }

        xml.WriteEndElement();
    }

    private static void WriteAlignment(XmlWriter xml, Format format)
    {
        xml.WriteStartElement("alignment", XlsxWriter.Main);
        if (format.Horizontal is HorizontalAlignment horizontal)
        {
            xml.WriteAttributeString("horizontal", horizontal switch
            {
                HorizontalAlignment.Left => "left",
                HorizontalAlignment.Right => "right",
                _ => "center",
            });
        }

        if (format.Vertical is VerticalAlignment vertical)
        {
            xml.WriteAttributeString("vertical", vertical switch
            {
                VerticalAlignment.Top => "top",
                VerticalAlignment.Bottom => "bottom",
                _ => "center",
            });
        }

        if (format.VerticalText)
        {
            xml.WriteAttributeString("textRotation", "90");
        }

        WriteFlag(xml, "wrapText", format.Wrap);
        WriteFlag(xml, "shrinkToFit", format.Shrink);
        xml.WriteEndElement();
    }

    private static void WriteFlag(XmlWriter xml, string name, bool on)
    {
        if (on)
        {
            xml.WriteAttributeString(name, "1");
        }
    }
}
