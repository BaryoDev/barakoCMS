using System.Globalization;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Forms.Blanks;

/// <summary>
/// Whether a file is the blank a map was made for, and still blank. Messages name places, never what is there,
/// because it may be a learner's.
/// </summary>
internal static class BlankCheck
{
    private const int MostPlaces = 10;

    /// <summary>For a file that is not the one the map was made from, and may come from anybody.</summary>
    public static void AnotherVersion(BlankMap map, WorkbookPackage package, WorkbookMap workbook, WorkbookContents contents)
    {
        string[] missing = [.. map.Anchors
            .Where(anchor => BlankMap.Words(contents.Sheet(anchor.Sheet)?[anchor.At]?.Text) != BlankMap.Words(anchor.Text))
            .Select(anchor => $"{anchor.Sheet}!{anchor.At}")];
        if (missing.Length > 0)
        {
            throw new WorkbookException(
                $"This is not the {map.Form} blank the map was made for, and its printed text differs at {Named(missing)}.");
        }

        ForeignParts.Refuse(package, ForeignParts.OfWorkbooks, [.. map.Reviewed.Where(reviewed => reviewed.Sheet is null).Select(reviewed => reviewed.Place)]);
        CheckFormulas(map, package, workbook);
    }

    /// <summary>
    /// Every cell the map can write to, also in rows this list does not reach, and in another version the cells it
    /// leaves open. A name left in either would come back in the copy.
    /// </summary>
    public static void IsBlank(BlankMap map, WorkbookContents contents, bool known)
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

        if (!known)
        {
            taken.AddRange(map.Open.SelectMany(open => WrittenIn(open, map, contents)));
        }

        if (taken.Count > 0)
        {
            throw new WorkbookException($"The blank is not blank. It already has something at {Named(taken.Distinct())}.");
        }
    }

    private static IEnumerable<string> WrittenIn(OpenCells open, BlankMap map, WorkbookContents contents) =>
        contents.Sheet(open.Sheet)?.Cells
            .Where(cell => CellRange.Parse(open.Range).Contains(cell.Key)
                && !map.HasFormulaAt(open.Sheet, cell.Key)
                && (cell.Value.Number is not null || (Letters(cell.Value.Text) is { Length: > 0 } text && text != Letters(open.Printed.GetValueOrDefault(cell.Key.ToString())))))
            .Select(cell => $"{open.Sheet}!{cell.Key}") ?? [];

    private static void CheckFormulas(BlankMap map, WorkbookPackage package, WorkbookMap workbook)
    {
        List<string> added = [];
        bool reachesOut = FormulaText.ReachesOut(workbook.Workbook);
        foreach (SheetEntry sheet in workbook.Sheets)
        {
            System.Xml.Linq.XDocument document = package.ReadXml(sheet.Part);
            reachesOut |= FormulaText.ReachesOut(document);
            added.AddRange(SheetReader.Cells(document.Root)
                .Where(cell => WorkbookMap.Children(cell.Cell, "f").Any() && !map.HasFormulaAt(sheet.Label, cell.At))
                .Select(cell => $"{sheet.Label}!{cell.At}"));
        }

        if (reachesOut)
        {
            throw new WorkbookException($"This version of the {map.Form} blank has a formula that starts another program or reads another file.");
        }

        if (added.Count > 0)
        {
            throw new WorkbookException($"This version of the {map.Form} blank has a formula where the official one has none, at {Named(added)}.");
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

    private static string Named(IEnumerable<string> places) => string.Join(", ", places.Take(MostPlaces));

    /// <summary>Without spaces and the lines people write on, which differ from one copy to the next.</summary>
    private static string Letters(string? text) => string.Concat((text ?? "").Where(letter => !char.IsWhiteSpace(letter) && letter != '_'));
}
