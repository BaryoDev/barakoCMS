using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Module.Tests;

/// <summary>
/// A workbook with the printed text a map looks for and nothing else. It is not a DepEd file, and it passes
/// for another version of the blank, which is what a school's own copy often is.
/// </summary>
internal static class MadeUpBlank
{
    public static byte[] Of(BlankMap map, params (string Sheet, string At, string Text)[] also)
    {
        var printed = map.Anchors.Select(a => (a.Sheet, a.At, a.Text)).Concat(also).ToLookup(p => p.Sheet);
        return XlsxWriter.Write(new WorkbookModel([.. map.Sheets.Select(s => Sheet(s.Name, printed[s.Name]))]));
    }

    private static SheetModel Sheet(string name, IEnumerable<(string Sheet, string At, string Text)> printed) => new(
        name,
        new PageSetup(PaperSize.A4, PageOrientation.Portrait),
        [],
        [
            .. printed
                .Select(p => new CellModel(CellAddress.Parse(p.At), CellContent.Text(p.Text), CellStyle.Plain))
                .GroupBy(c => c.At.Row)
                .OrderBy(r => r.Key)
                .Select(r => new RowModel(r.Key, null, [.. r.OrderBy(c => c.At.Column)])),
        ],
        [],
        []);
}
