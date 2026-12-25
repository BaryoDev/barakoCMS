using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using barakoCMS.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PhSchool.Module.Forms;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Module.Tests;

/// <summary>
/// A workbook with the printed text a map looks for and nothing else. It is not a DepEd file, so only the forms of
/// this class take it: they are the real maps with the sum of the made-up file beside the official one.
/// </summary>
internal static class MadeUpBlank
{
    /// <summary>Left on every hidden sheet the map wants emptied, in the cells it wants emptied.</summary>
    public const string Leftover = "Naiwang Pangalan";

    private const string Hidden = "Nakatago";

    // A workbook is another file each time it is made, so each form has one that is kept.
    private static readonly Lazy<IReadOnlyDictionary<string, byte[]>> Kept = new(() => OfficialForms.All.Where(f => f.Map is not null).ToDictionary(f => f.Id, f => Build(Sheets(f.Map!, []))));

    /// <summary>The forms as a test host has them.</summary>
    public static readonly Lazy<FormCatalog> Forms = new(() => new FormCatalog([.. OfficialForms.All.Select(f => f.Map is null ? f : f with { Map = Taking(f.Map, Kept.Value[f.Id]) })]));

    public static byte[] Of(string form) => [.. Kept.Value[form]];

    /// <summary>One somebody typed in. No form takes it.</summary>
    public static byte[] With(string form, params (string Sheet, string At, string Text)[] typed) => Build(Sheets(OfficialForms.Find(form)!.Map!, typed));

    private static BlankMap Taking(BlankMap map, byte[] file) =>
        map with { Blank = map.Blank with { AlsoIssuedAs = [new ReissuedBlank(Convert.ToHexString(SHA256.HashData(file)), "Made up by the tests")] } };

    private static List<SheetModel> Sheets(BlankMap map, IEnumerable<(string Sheet, string At, string Text)> also)
    {
        var words = map.Sheets.SelectMany(s => s.Cells.Select(c => (Sheet: s.Name, c.At, c.Printed)))
            .Concat(map.Repeats.SelectMany(r => r.Places.SelectMany(p => r.Cells.Select(c => (p.Sheet, At: CellAddress.Parse(c.At).Offset(0, p.RowsDown).ToString(), Printed: c.Printed ?? c.Replaces)))))
            .Where(c => c.Printed is not null)
            .Select(c => (c.Sheet, c.At, Text: c.Printed!))
            .Concat(map.Sheets.SelectMany(s => s.Blocks.SelectMany(b => b.Cells.Where(c => c.Replaces == "#index").SelectMany(c => Enumerable.Range(0, b.ItemsPerPage)
                .Select(i => (Sheet: s.Name, At: CellAddress.Parse(c.At).Offset(0, i * b.RowsPerItem).ToString(), Text: $"{i + 1}"))))));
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

/// <summary>Gives a test host the forms that take a made-up blank. Nothing outside the tests can do this.</summary>
internal sealed class MadeUpBlanksModule : IBarakoModule
{
    public string Name => "PhSchool.MadeUpBlanks";

    public int ContractVersion => ModuleContract.Version;

    public string? Description => "The official forms, which also take the blanks the tests made up, and a clock a test can set.";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.Replace(ServiceDescriptor.Singleton(MadeUpBlank.Forms.Value));
        var clock = new TestClock();
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
        services.AddSingleton(clock);
    }
}
