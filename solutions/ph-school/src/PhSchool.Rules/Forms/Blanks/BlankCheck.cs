using System.Globalization;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Forms.Blanks;

/// <summary>
/// Whether the cells a map writes to are as the map says. The file is known by then, so this finds a map that is wrong
/// about one of the files it lists. Messages name places, never what is there.
/// </summary>
internal static class BlankCheck
{
    private const int MostPlaces = 10;

    /// <summary>Every cell the map can write to, also in rows a list does not reach.</summary>
    public static void IsBlank(BlankMap map, WorkbookContents contents)
    {
        List<string> taken = [];
        foreach (((string sheet, CellAddress at), string? printed) in MappedCells(map.ToLayout(_ => true)))
        {
            CellValue? found = contents.Sheet(sheet)?.Cells.GetValueOrDefault(at);
            if (Letters(found?.ToString() + found?.Formula) != Letters(printed))
            {
                taken.Add($"{sheet}!{at}");
            }
        }

        if (taken.Count > 0)
        {
            throw new WorkbookException($"The blank is not blank. It already has something at {string.Join(", ", taken.Distinct().Take(MostPlaces))}.");
        }
    }

    /// <summary>What the blank has to have in each cell the map can write to. Most are empty.</summary>
    private static Dictionary<(string Sheet, CellAddress At), string?> MappedCells(FormLayout layout)
    {
        Dictionary<(string Sheet, CellAddress At), string?> cells = [];
        foreach (SheetLayout sheet in layout.Sheets)
        {
            foreach (CellLayout cell in sheet.Cells)
            {
                cells[(sheet.Name, CellAddress.Parse(cell.At))] = cell.Printed ?? cell.Replaces;
            }

            foreach (BlockLayout block in sheet.Blocks)
            {
                foreach (CellLayout cell in block.Cells)
                {
                    for (int item = 0; item < block.ItemsPerPage; item++)
                    {
                        cells[(sheet.Name, CellAddress.Parse(cell.At).Offset(0, item * block.RowsPerItem))] =
                            cell.Replaces == "#index" ? (item + 1).ToString(CultureInfo.InvariantCulture) : cell.Printed ?? cell.Replaces;
                    }
                }
            }
        }

        return cells;
    }

    /// <summary>Without spaces and the lines people write on, which a map does not repeat exactly.</summary>
    private static string Letters(string? text) => string.Concat((text ?? "").Where(letter => !char.IsWhiteSpace(letter) && letter != '_'));
}
