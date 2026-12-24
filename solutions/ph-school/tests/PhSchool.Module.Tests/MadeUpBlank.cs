using System.IO.Compression;
using System.Text;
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
    /// <summary>Left on every hidden sheet the map wants emptied, in the cells it wants emptied.</summary>
    public const string Leftover = "Naiwang Pangalan";

    private const string Hidden = "Nakatago";

    public static byte[] Of(BlankMap map, params (string Sheet, string At, string Text)[] also) => Build(Sheets(map, also));

    /// <summary>The same with one more sheet, the way a person keeps notes beside a form.</summary>
    public static byte[] WithSheet(BlankMap map, string name, params (string At, string Text)[] cells) =>
        Build([.. Sheets(map, []), Sheet(name, cells.Select(c => (name, c.At, c.Text)))]);

    /// <summary>The same without the hidden sheets, as a school that tidied its copy has it.</summary>
    public static byte[] WithoutHiddenSheets(BlankMap map) => Build([.. Sheets(map, []).Where(s => !s.Name.StartsWith(Hidden, StringComparison.Ordinal))]);

    private static List<SheetModel> Sheets(BlankMap map, IEnumerable<(string Sheet, string At, string Text)> also)
    {
        var words = map.Sheets.SelectMany(s => s.Cells.Select(c => (Sheet: s.Name, c.At, c.Printed)))
            .Concat(map.Repeats.SelectMany(r => r.Places.SelectMany(p => r.Cells.Select(c => (p.Sheet, At: CellAddress.Parse(c.At).Offset(0, p.RowsDown).ToString(), c.Printed)))))
            .Where(c => c.Printed is not null)
            .Select(c => (c.Sheet, c.At, Text: c.Printed!));
        var printed = map.Anchors.Select(a => (a.Sheet, a.At, a.Text)).Concat(words).DistinctBy(p => (p.Sheet, p.At)).Concat(also).ToLookup(p => p.Sheet);
        var sheets = map.Sheets.Select(s => Sheet(s.Name, printed[s.Name])).ToList();
        foreach (var hidden in map.Clear.Where(c => c.Sheet[0] == '#').GroupBy(c => int.Parse(c.Sheet[1..])).OrderBy(g => g.Key))
        {
            sheets.Insert(hidden.Key - 1, Sheet($"{Hidden}{hidden.Key}", hidden.SelectMany(c => CellRange.Parse(c.Range).Cells()).Select(at => ("", at.ToString(), Leftover))));
        }

        return sheets;
    }

    private static byte[] Build(IReadOnlyList<SheetModel> sheets)
    {
        using var file = new MemoryStream();
        file.Write(XlsxWriter.Write(new WorkbookModel(sheets)));
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = zip.GetEntry("xl/workbook.xml")!;
            using var reader = new StreamReader(part.Open());
            var xml = reader.ReadToEnd().Replace($"name=\"{Hidden}", $"state=\"hidden\" name=\"{Hidden}", StringComparison.Ordinal);
            reader.Close();
            part.Delete();
            using var writer = zip.CreateEntry("xl/workbook.xml").Open();
            writer.Write(Encoding.UTF8.GetBytes(xml));
        }

        return file.ToArray();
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
