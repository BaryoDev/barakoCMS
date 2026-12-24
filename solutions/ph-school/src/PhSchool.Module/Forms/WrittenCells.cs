using System.Globalization;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Module.Forms;

/// <summary>
/// What somebody already wrote on a file sent as a blank. The filler looks where it is about to write and for
/// numbers anywhere, so without this a name another school left in an unused row would come back.
/// </summary>
internal static class WrittenCells
{
    /// <summary>Places only, never what is there.</summary>
    public static IReadOnlyList<string> In(BlankMap map, WorkbookContents file)
    {
        var mapped = MappedCells(map).Where(c => file.Sheet(c.Sheet)?.Cells.ContainsKey(c.At) == true && !HasPrintedWords(map, c.Sheet, c.At));

        // An open cell can hold printed text, so only a number there is taken for a grade.
        var open = map.Open.SelectMany(o => CellRange.Parse(o.Range).Cells().Select(at => (o.Sheet, At: at)))
            .Where(c => file.Sheet(c.Sheet)?.Cells.GetValueOrDefault(c.At) is { } value && IsNumber(value));
        return [.. mapped.Concat(open).Distinct().Select(c => $"{c.Sheet}!{c.At}")];
    }

    /// <summary>Every cell the map can write to, for the most items the blank has room for.</summary>
    private static IEnumerable<(string Sheet, CellAddress At)> MappedCells(BlankMap map)
    {
        foreach (var sheet in map.Sheets)
        {
            foreach (var cell in sheet.Cells)
            {
                yield return (sheet.Name, CellAddress.Parse(cell.At));
            }

            foreach (var block in sheet.Blocks)
            {
                foreach (var row in Enumerable.Range(0, block.ItemsPerPage))
                {
                    foreach (var cell in block.Cells)
                    {
                        yield return (sheet.Name, CellAddress.Parse(cell.At).Offset(0, row * block.RowsPerItem));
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
                    yield return (place.Sheet, CellAddress.Parse(cell.At).Offset(0, place.RowsDown));
                }
            }
        }
    }

    /// <summary>A cell the blank prints words in is compared with them by the filler.</summary>
    private static bool HasPrintedWords(BlankMap map, string sheet, CellAddress at) =>
        map.Sheets.Any(s => s.Name == sheet && s.Cells.Any(c => c.Printed is not null && CellAddress.Parse(c.At) == at));

    private static bool IsNumber(CellValue value) =>
        value.Number is not null || double.TryParse(value.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
}
