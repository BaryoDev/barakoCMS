using System.Globalization;

namespace PhSchool.Rules.Forms.Workbooks;

public enum WorkbookDifferenceKind
{
    /// <summary>A sheet that only one workbook has.</summary>
    Sheet,
    Text,
    Number,

    /// <summary>Text on one side and a number on the other, for example an LRN that lost its zeros.</summary>
    TextAgainstNumber,
    Formula,
    Merge,
    ColumnWidth,
}

/// <summary>
/// One difference. An empty side means that workbook has nothing there. It may carry what a cell holds, so
/// a difference between two filled forms is a learner's record and does not belong in a log.
/// </summary>
public sealed record WorkbookDifference(string Sheet, string? At, WorkbookDifferenceKind Kind, string First, string Second);

public sealed record CompareOptions
{
    /// <summary>
    /// Cells to skip: <c>SF1!B7</c>, <c>'School Form 1'!B7:C9</c>, or <c>B7</c> for every sheet.
    /// </summary>
    public IReadOnlyList<string> IgnoreCells { get; init; } = [];

    /// <summary>Takes the first sheet with the first and so on, for workbooks that name their sheets differently.</summary>
    public bool MatchSheetsByPosition { get; init; }

    /// <summary>Treats any run of spaces and line breaks as one space, and ignores it at the ends.</summary>
    public bool IgnoreSpacing { get; init; }

    public bool CompareFormulas { get; init; } = true;

    public double ColumnWidthTolerance { get; init; } = 0.01;
}

public static class WorkbookComparer
{
    public static IReadOnlyList<WorkbookDifference> Compare(byte[] first, byte[] second, CompareOptions? options = null) =>
        Compare(WorkbookContents.Read(first), WorkbookContents.Read(second), options);

    public static IReadOnlyList<WorkbookDifference> Compare(WorkbookContents first, WorkbookContents second, CompareOptions? options = null)
    {
        options ??= new CompareOptions();
        List<(string? Sheet, CellRange Range)> ignored = [.. options.IgnoreCells.Select(SheetReference.Parse)];
        List<WorkbookDifference> found = [];
        HashSet<int> matched = [];
        for (int i = 0; i < first.Sheets.Count; i++)
        {
            SheetContents sheet = first.Sheets[i];
            int other = options.MatchSheetsByPosition
                ? (i < second.Sheets.Count ? i : -1)
                : second.Sheets.ToList().FindIndex(s => string.Equals(s.Name, sheet.Name, StringComparison.OrdinalIgnoreCase));
            if (other < 0)
            {
                found.Add(new WorkbookDifference(sheet.Name, null, WorkbookDifferenceKind.Sheet, sheet.Name, ""));
                continue;
            }

            matched.Add(other);
            CompareCells(sheet, second.Sheets[other], options, ignored, found);
            CompareMerges(sheet, second.Sheets[other], found);
            CompareColumns(sheet, second.Sheets[other], options.ColumnWidthTolerance, found);
        }

        found.AddRange(second.Sheets
            .Where((_, i) => !matched.Contains(i))
            .Select(sheet => new WorkbookDifference(sheet.Name, null, WorkbookDifferenceKind.Sheet, "", sheet.Name)));
        return found;
    }

    private static void CompareCells(
        SheetContents first,
        SheetContents second,
        CompareOptions options,
        List<(string? Sheet, CellRange Range)> ignored,
        List<WorkbookDifference> found)
    {
        foreach (CellAddress at in first.Cells.Keys.Union(second.Cells.Keys).Order())
        {
            bool skip = ignored.Any(cell => cell.Range.Contains(at)
                && (cell.Sheet is null
                    || string.Equals(cell.Sheet, first.Name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cell.Sheet, second.Name, StringComparison.OrdinalIgnoreCase)));
            if (skip)
            {
                continue;
            }

            CellValue? a = first.Cells.GetValueOrDefault(at);
            CellValue? b = second.Cells.GetValueOrDefault(at);
            if (a is not null && b is not null && a.Formula is not null && a.Formula == b.Formula && (IsWaiting(a) || IsWaiting(b)))
            {
                continue;
            }

            string left = Shown(a, options);
            string right = Shown(b, options);
            bool mixed = (a?.Number is not null && b?.Text is not null) || (a?.Text is not null && b?.Number is not null);
            if (mixed || left != right)
            {
                WorkbookDifferenceKind kind = mixed ? WorkbookDifferenceKind.TextAgainstNumber
                    : a?.Number is not null || b?.Number is not null ? WorkbookDifferenceKind.Number
                    : WorkbookDifferenceKind.Text;
                found.Add(new WorkbookDifference(first.Name, at.ToString(), kind, left, right));
            }

            if (options.CompareFormulas && a?.Formula != b?.Formula)
            {
                found.Add(new WorkbookDifference(
                    first.Name, at.ToString(), WorkbookDifferenceKind.Formula, a?.Formula ?? "", b?.Formula ?? ""));
            }
        }
    }

    /// <summary>A formula without a stored result, as in a filled workbook nobody has opened yet.</summary>
    private static bool IsWaiting(CellValue value) => value.Text is null && value.Number is null;

    private static string Shown(CellValue? value, CompareOptions options)
    {
        string text = value?.ToString() ?? "";
        return options.IgnoreSpacing ? string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : text;
    }

    private static void CompareMerges(SheetContents first, SheetContents second, List<WorkbookDifference> found)
    {
        HashSet<CellRange> a = [.. first.Merges];
        HashSet<CellRange> b = [.. second.Merges];
        foreach (CellRange merge in a.Union(b).Where(merge => a.Contains(merge) != b.Contains(merge)).OrderBy(merge => merge.From))
        {
            string text = merge.ToString();
            found.Add(new WorkbookDifference(
                first.Name, text, WorkbookDifferenceKind.Merge, a.Contains(merge) ? text : "", b.Contains(merge) ? text : ""));
        }
    }

    private static void CompareColumns(SheetContents first, SheetContents second, double tolerance, List<WorkbookDifference> found)
    {
        // A width is often set for thousands of columns at once, so columns that differ the same way are named together.
        double[] a = Widths(first);
        double[] b = Widths(second);
        int next;
        for (int from = 1; from < a.Length; from = next)
        {
            next = from + 1;
            while (next < a.Length && a[next] == a[from] && b[next] == b[from])
            {
                next++;
            }

            if (Math.Abs(a[from] - b[from]) > tolerance)
            {
                string start = CellAddress.ColumnName(from);
                string end = CellAddress.ColumnName(next - 1);
                found.Add(new WorkbookDifference(
                    first.Name,
                    start == end ? start : $"{start}:{end}",
                    WorkbookDifferenceKind.ColumnWidth,
                    a[from].ToString("0.##", CultureInfo.InvariantCulture),
                    b[from].ToString("0.##", CultureInfo.InvariantCulture)));
            }
        }
    }

    private static double[] Widths(SheetContents sheet)
    {
        double[] widths = new double[CellAddress.MaxColumn + 1];
        Array.Fill(widths, sheet.DefaultColumnWidth);
        foreach (ColumnWidth column in sheet.Columns)
        {
            widths.AsSpan(column.From, column.To - column.From + 1).Fill(column.Width);
        }

        return widths;
    }
}

internal static class SheetReference
{
    /// <summary>Reads <c>B7</c>, <c>SF1!B7:C9</c> and <c>'It''s'!$B$7</c>.</summary>
    public static (string? Sheet, CellRange Range) Parse(string text) =>
        TryParse(text, out (string? Sheet, CellRange Range) reference)
            ? reference
            : throw new FormatException($"'{text}' is not a cell or a range of cells.");

    public static bool TryParse(string text, out (string? Sheet, CellRange Range) reference)
    {
        reference = default;
        int mark = text.LastIndexOf('!');
        if (!CellRange.TryParse(text[(mark + 1)..], out CellRange range))
        {
            return false;
        }

        string? sheet = mark < 0 ? null : text[..mark];
        if (sheet is ['\'', .., '\''])
        {
            sheet = sheet[1..^1].Replace("''", "'");
        }

        reference = (sheet, range);
        return true;
    }
}
