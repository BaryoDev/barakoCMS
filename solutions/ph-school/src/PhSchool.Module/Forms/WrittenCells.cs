using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Module.Forms;

/// <summary>
/// What somebody already wrote on a file sent as a blank. The filler looks where it is about to write and for
/// numbers anywhere, so without this a name left in an unused row or an open cell would come back.
/// </summary>
internal static class WrittenCells
{
    /// <summary>Places only, never what is there.</summary>
    public static IReadOnlyList<string> In(BlankMap map, WorkbookContents file)
    {
        var mapped = MappedCells(map)
            .Where(c => file.Sheet(c.Sheet)?.Cells.GetValueOrDefault(c.At) is { } value && !IsSpace(value) && (c.Printed is null || Letters(c.Printed) != Letters(value.Text)))
            .Select(c => (c.Sheet, c.At));

        var open = map.Open.SelectMany(o => CellRange.Parse(o.Range).Cells().Select(at => (o.Sheet, At: at)))
            .Where(c => file.Sheet(c.Sheet)?.Cells.GetValueOrDefault(c.At) is { } value && !IsPrinted(map, c.Sheet, c.At, value));
        return [.. mapped.Concat(open).Distinct().Select(c => $"{c.Sheet}!{c.At}")];
    }

    /// <summary>Every cell the map can write to, for the most items the blank has room for, and the words printed in it.</summary>
    private static IEnumerable<(string Sheet, CellAddress At, string? Printed)> MappedCells(BlankMap map)
    {
        foreach (var sheet in map.Sheets)
        {
            foreach (var cell in sheet.Cells)
            {
                yield return (sheet.Name, CellAddress.Parse(cell.At), cell.Printed);
            }

            foreach (var block in sheet.Blocks)
            {
                foreach (var row in Enumerable.Range(0, block.ItemsPerPage))
                {
                    foreach (var cell in block.Cells)
                    {
                        yield return (sheet.Name, CellAddress.Parse(cell.At).Offset(0, row * block.RowsPerItem), cell.Printed);
                    }
                }
            }
        }

        foreach (var repeat in map.Repeats)
        {
            foreach (var place in repeat.Places)
            {
                foreach (var cell in repeat.Cells)
                {
                    yield return (place.Sheet, CellAddress.Parse(cell.At).Offset(0, place.RowsDown), cell.Printed);
                }
            }
        }
    }

    /// <summary>
    /// What the official blanks print in cells their maps leave open. A map does not say it, and text there
    /// is otherwise taken for something a person typed.
    /// </summary>
    private static readonly (string Form, string At, string Text)[] PrintedInOpenCells =
    [
        ("SF5", "L61", "School Form 5: Page ____ of ________"),
        ("SF5-K", "A58", "FEMALE"),
        ("SF10-ES", "AF1", "Page 2 of ________"),
    ];

    private static bool IsSpace(CellValue value) => value.Number is null && value.Formula is null && string.IsNullOrWhiteSpace(value.Text);

    /// <summary>A formula that shows nothing is part of the blank, such as one that numbers the rows.</summary>
    private static bool IsPrinted(BlankMap map, string sheet, CellAddress at, CellValue value) =>
        (value.Number is null && Letters(value.Text).Length == 0)
        || PrintedInOpenCells.Any(p => p.Form == map.Form && map.Sheets.Any(s => s.Name == sheet) && CellAddress.Parse(p.At) == at && Letters(p.Text) == Letters(value.Text));

    /// <summary>Without spaces and the lines people write on, which differ from one copy to the next.</summary>
    private static string Letters(string? text) => string.Concat((text ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '_'));
}
