#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using PhSchool.Rules.Forms;

namespace PhSchool.Rules.Grading.ReportCard;

/// <summary>A cell whose text may go on to a second sheet.</summary>
/// <param name="At">The address in the layout.</param>
/// <param name="Heading">Null for a narrative, whose heading is its learning area in the first column.</param>
/// <param name="Prefix">What the cell starts with before the text itself.</param>
internal sealed record LongText(string At, string? Heading, string Prefix);

/// <summary>
/// Gives every row the height its text needs. The forms engine draws fixed heights, and a longer text would be
/// cut on paper without a warning.
/// </summary>
internal static class CardFitting
{
    private const string ContinuedSheet = "Continued";
    private const double A4Height = 841.9;
    private const double A4Width = 595.3;
    private const double PointsPerInch = 72;
    private const double TallestRow = 400;
    private const double DefaultFontSize = 10;
    private const double SmallestFontSize = 8;

    public static DrawnForm Fit(DrawnForm form, IReadOnlyList<LongText> longTexts, string whoseCard)
    {
        SheetModel sheet = form.Workbook.Sheets[0];
        Dictionary<CellAddress, LongText> movable = MovableIn(form, longTexts);
        HashSet<int> longRows = [.. movable.Keys.Select(at => at.Row)];
        for (double largest = DefaultFontSize; largest >= SmallestFontSize; largest--)
        {
            SheetModel fitted = Resize(sheet, largest, new HashSet<int>());
            if (Fits(fitted))
            {
                return With(form, [fitted], []);
            }
        }

        SortedDictionary<CellAddress, (string Heading, string Text)> moved = [];
        SheetModel tight = Resize(sheet, SmallestFontSize, longRows);
        while (!Fits(tight) && Longest(tight, movable.Keys) is CellModel longest)
        {
            LongText from = movable[longest.At];
            movable.Remove(longest.At);
            moved[longest.At] = (from.Heading ?? AreaOf(sheet, longest.At), longest.DisplayText[from.Prefix.Length..]);
            sheet = Replace(sheet, longest.At, CellContent.Text(from.Prefix + "See the next page."));
            tight = Resize(sheet, SmallestFontSize, longRows);
        }

        return With(form, moved.Count == 0 ? [tight] : [tight, Continued(sheet.Page, whoseCard, moved.Values)], Problems(tight));
    }

    private static DrawnForm With(DrawnForm form, IReadOnlyList<SheetModel> sheets, IEnumerable<DrawProblem> problems)
    {
        Dictionary<CellAddress, CellContent> contents = sheets[0].Rows.SelectMany(row => row.Cells).ToDictionary(cell => cell.At, cell => cell.Content);
        return form with
        {
            Workbook = new WorkbookModel(sheets),
            BoundCells = [.. form.BoundCells.Select(cell => cell with { Content = contents[cell.DrawnAt] })],
            Problems = [.. form.Problems, .. problems],
        };
    }

    private static Dictionary<CellAddress, LongText> MovableIn(DrawnForm form, IReadOnlyList<LongText> longTexts)
    {
        Dictionary<CellAddress, LongText> movable = [];
        foreach (LongText text in longTexts)
        {
            CellAddress at = CellAddress.Parse(text.At);
            if (form.BoundCells.FirstOrDefault(cell => cell.At == at && cell.Content is TextContent) is BoundCell cell)
            {
                movable[cell.DrawnAt] = text;
            }
        }

        return movable;
    }

    /// <param name="tightRows">Rows that lose the empty lines under their text, which are there to write on.</param>
    private static SheetModel Resize(SheetModel sheet, double largest, IReadOnlySet<int> tightRows) => sheet with
    {
        Rows = [.. sheet.Rows.Select(row =>
        {
            List<CellModel> cells = [.. row.Cells.Select(cell => Resize(sheet, cell, largest))];
            double needed = cells.Select(cell => HeightOf(sheet, cell)).DefaultIfEmpty(0).Max();
            double given = tightRows.Contains(row.Number) ? 0 : row.Height ?? sheet.DefaultRowHeight ?? 0;
            return row with { Cells = cells, Height = Math.Max(given, Math.Ceiling(needed)) };
        })],
    };

    private static CellModel Resize(SheetModel sheet, CellModel cell, double largest)
    {
        double size = SizeOf(cell.Style);
        CellStyle style = size > DefaultFontSize || size <= largest ? cell.Style : cell.Style with { FontSize = largest };
        bool wraps = cell.Content is TextContent && LinesOf(sheet, cell with { Style = style }).Count > 1;
        return cell with { Style = wraps ? style with { Wrap = true } : style };
    }

    private static double SizeOf(CellStyle style) => style.FontSize ?? DefaultFontSize;

    private static IReadOnlyList<string> LinesOf(SheetModel sheet, CellModel cell) =>
        TextWidths.Wrap(cell.DisplayText, WidthOf(sheet, cell.At), SizeOf(cell.Style), cell.Style.Bold == true);

    private static double HeightOf(SheetModel sheet, CellModel cell) =>
        cell.Content is TextContent ? HeightOf(LinesOf(sheet, cell).Count, SizeOf(cell.Style)) : 0;

    private static double HeightOf(int lines, double fontSize) => (lines * fontSize * 1.2) + 2.5;

    /// <summary>In points, without the space a spreadsheet leaves at both sides. A character is 7 pixels wide.</summary>
    private static double WidthOf(SheetModel sheet, CellAddress at) =>
        WidthOf(sheet, at.Column, sheet.MergeStartingAt(at)?.To.Column ?? at.Column) - 4.5;

    private static double WidthOf(SheetModel sheet, int first, int last) =>
        sheet.Columns.Sum(column => column.Width * Math.Max(0, Math.Min(column.To, last) - Math.Max(column.From, first) + 1)) * 7 * 0.75;

    /// <summary>Columns a little wider than the page make the whole sheet print smaller, so more height fits as well.</summary>
    private static bool Fits(SheetModel sheet)
    {
        double height = A4Height - ((sheet.Page.Margins.Top + sheet.Page.Margins.Bottom) * PointsPerInch);
        double width = A4Width - ((sheet.Page.Margins.Left + sheet.Page.Margins.Right) * PointsPerInch);
        double scale = Math.Min(1, width / WidthOf(sheet, 1, sheet.Columns.Max(column => column.To)));
        return sheet.Rows.All(row => row.Height <= TallestRow) && sheet.Rows.Sum(row => row.Height!.Value) * scale <= height;
    }

    /// <summary>The long text that takes the most lines. Moving one of two lines or fewer would save nothing.</summary>
    private static CellModel? Longest(SheetModel sheet, IReadOnlyCollection<CellAddress> longTexts) => sheet.Rows
        .SelectMany(row => row.Cells)
        .Where(cell => longTexts.Contains(cell.At))
        .Select(cell => (Cell: cell, Lines: LinesOf(sheet, cell).Count))
        .Where(cell => cell.Lines > 2)
        .OrderByDescending(cell => cell.Lines)
        .Select(cell => cell.Cell)
        .FirstOrDefault();

    private static string AreaOf(SheetModel sheet, CellAddress at) =>
        sheet.Rows.First(row => row.Number == at.Row).Cells.First(cell => cell.At.Column == 1).DisplayText.Trim();

    private static SheetModel Replace(SheetModel sheet, CellAddress at, CellContent content) => sheet with
    {
        Rows = [.. sheet.Rows.Select(row => row.Number != at.Row
            ? row
            : row with { Cells = [.. row.Cells.Select(cell => cell.At == at ? cell with { Content = content } : cell)] })],
    };

    private static IEnumerable<DrawProblem> Problems(SheetModel sheet)
    {
        if (Fits(sheet))
        {
            return [];
        }

        CellModel tallest = sheet.Rows.SelectMany(row => row.Cells).MaxBy(cell => HeightOf(sheet, cell))!;
        return [new DrawProblem(DrawProblemKind.DoesNotFit, sheet.Name, tallest.At.ToString(), "the page")];
    }

    private static SheetModel Continued(PageSetup page, string whoseCard, IEnumerable<(string Heading, string Text)> moved)
    {
        List<RowModel> rows = [];
        double columnWidth = Math.Floor((A4Width - ((page.Margins.Left + page.Margins.Right) * PointsPerInch)) / 0.75 / 7);
        SheetModel sheet = new(ContinuedSheet, page, [new ColumnWidth(1, 1, columnWidth)], [], [], []);

        void Add(string text, CellStyle style)
        {
            CellModel cell = new(new CellAddress(1, rows.Count + 1), CellContent.Text(text), style with { Wrap = true, Vertical = VerticalAlignment.Top });
            rows.Add(new RowModel(cell.At.Row, Math.Max(12, Math.Ceiling(HeightOf(sheet, cell))), [cell]));
        }

        Add(ReportCard.Title + ", continued", new CellStyle(FontSize: 13, Bold: true));
        Add(whoseCard, new CellStyle());
        foreach ((string heading, string text) in moved)
        {
            Add("", new CellStyle());
            Add(heading, new CellStyle(Bold: true));
            // One row for each line, so a page can end after any of them.
            foreach (string line in TextWidths.Wrap(text, WidthOf(sheet, new CellAddress(1, 1)), DefaultFontSize, bold: false))
            {
                Add(line, new CellStyle());
            }
        }

        return sheet with { Rows = rows };
    }
}
