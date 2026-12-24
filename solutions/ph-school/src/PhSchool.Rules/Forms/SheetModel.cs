using System.Globalization;
using System.Text.Json.Serialization;

namespace PhSchool.Rules.Forms;

/// <summary>A drawn form, before anything decides whether it becomes a workbook or a web page.</summary>
public sealed record WorkbookModel(IReadOnlyList<SheetModel> Sheets);

/// <summary>
/// One sheet. Rows and cells are in order. A row that is not listed is empty with the default height.
/// </summary>
public sealed record SheetModel(
    string Name,
    PageSetup Page,
    IReadOnlyList<ColumnWidth> Columns,
    IReadOnlyList<RowModel> Rows,
    IReadOnlyList<CellRange> Merges,
    IReadOnlyList<int> PageBreaksAfterRows)
{
    public double? DefaultRowHeight { get; init; }

    /// <summary>The merged range that starts at this cell, which a web page draws as a row and column span.</summary>
    public CellRange? MergeStartingAt(CellAddress cell)
    {
        foreach (CellRange merge in Merges)
        {
            if (merge.From == cell)
            {
                return merge;
            }
        }

        return null;
    }

    /// <summary>True for a cell hidden under a merged range, which a web page leaves out.</summary>
    public bool IsCoveredByMerge(CellAddress cell) =>
        Merges.Any(merge => merge.Contains(cell) && merge.From != cell);
}

/// <summary>Row height in points.</summary>
public sealed record RowModel(int Number, double? Height, IReadOnlyList<CellModel> Cells);

/// <summary>Column width in characters of the default font, the unit a spreadsheet uses.</summary>
public sealed record ColumnWidth(int From, int To, double Width);

public sealed record CellModel(CellAddress At, CellContent Content, CellStyle Style)
{
    /// <summary>The value as a reader sees it, with the number format of the style applied.</summary>
    public string DisplayText => Content switch
    {
        TextContent text => text.Value,
        NumberContent number => Style.Format(number.Value),
        _ => "",
    };
}

public abstract record CellContent
{
    private protected CellContent()
    {
    }

    public static CellContent Empty { get; } = new EmptyContent();

    public static CellContent Text(string value) => value.Length == 0 ? Empty : new TextContent(value);

    public static CellContent Number(decimal value) => new NumberContent(value);
}

/// <summary>Always text in the workbook, whatever it looks like: an LRN keeps its zeros and "=1" is not a formula.</summary>
public sealed record TextContent(string Value) : CellContent;

public sealed record NumberContent(decimal Value) : CellContent;

public sealed record EmptyContent : CellContent;

public enum PaperSize
{
    Letter,
    Legal,
    A4,

    /// <summary>8.5 by 13 inches.</summary>
    Folio,
    A3,
}

public enum PageOrientation
{
    Portrait,
    Landscape,
}

/// <summary>In inches.</summary>
public sealed record PageMargins(
    double Left = 0.5,
    double Right = 0.5,
    double Top = 0.5,
    double Bottom = 0.5,
    double Header = 0.3,
    double Footer = 0.3);

/// <summary><c>Scale</c> is a percentage and is used only when <c>FitToWidth</c> is false.</summary>
public sealed record PageSetup(
    PaperSize Paper,
    PageOrientation Orientation,
    PageMargins? Margins = null,
    bool FitToWidth = true,
    int? Scale = null,
    bool CentreHorizontally = false)
{
    public PageMargins Margins { get; init; } = Margins ?? new PageMargins();
}

public enum HorizontalAlignment
{
    Left,
    Centre,
    Right,
}

public enum VerticalAlignment
{
    Top,
    Centre,
    Bottom,
}

public enum BorderLine
{
    None,
    Hair,
    Thin,
    Medium,
    Thick,
    Double,
}

[Flags]
public enum BorderSides
{
    None = 0,
    Left = 1,
    Right = 2,
    Top = 4,
    Bottom = 8,
    All = Left | Right | Top | Bottom,
}

/// <summary>How a cell looks. A property left null is not set, so styles can be laid over each other.</summary>
public sealed record CellStyle(
    string? FontName = null,
    double? FontSize = null,
    bool? Bold = null,
    bool? Italic = null,
    bool? Underline = null,
    HorizontalAlignment? Horizontal = null,
    VerticalAlignment? Vertical = null,
    bool? Wrap = null,
    bool? ShrinkToFit = null,
    bool? VerticalText = null,
    BorderLine? Border = null,
    BorderSides? Sides = null,
    string? Fill = null,
    int? Decimals = null,
    bool? Thousands = null)
{
    public static CellStyle Plain { get; } = new();

    /// <summary>This style with every property the other one sets replaced.</summary>
    public CellStyle Under(CellStyle over) => new(
        over.FontName ?? FontName,
        over.FontSize ?? FontSize,
        over.Bold ?? Bold,
        over.Italic ?? Italic,
        over.Underline ?? Underline,
        over.Horizontal ?? Horizontal,
        over.Vertical ?? Vertical,
        over.Wrap ?? Wrap,
        over.ShrinkToFit ?? ShrinkToFit,
        over.VerticalText ?? VerticalText,
        over.Border ?? Border,
        over.Sides ?? Sides,
        over.Fill ?? Fill,
        over.Decimals ?? Decimals,
        over.Thousands ?? Thousands);

    /// <summary>The spreadsheet number format, or null for the general one.</summary>
    [JsonIgnore]
    public string? NumberFormat
    {
        get
        {
            if (Decimals is null && Thousands != true)
            {
                return null;
            }

            string whole = Thousands == true ? "#,##0" : "0";
            return Decimals is > 0 and int places ? $"{whole}.{new string('0', places)}" : whole;
        }
    }

    public string Format(decimal value) =>
        value.ToString(NumberFormat ?? "0.############################", CultureInfo.InvariantCulture);
}
