using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>Fills the real blanks. Every test that needs one is skipped where the folder with the blanks is not there.</summary>
public sealed class OfficialBlankTests
{
    private static readonly Dictionary<string, FormObject> Samples = new()
    {
        ["sf5"] = SampleBlankData.Sf5(),
        ["sf10-jhs"] = SampleBlankData.Sf10Jhs(),
    };

    public static TheoryData<string> Names => [.. Samples.Keys];

    [Fact]
    public void Every_map_in_the_folder_is_sound_and_has_a_sample_here()
    {
        string[] names = [.. Directory.GetFiles(BlankMapFiles.MapFolder, "*.json").Select(file => Path.GetFileNameWithoutExtension(file)!)];

        names.Should().NotBeEmpty();
        names.Should().BeEquivalentTo(Samples.Keys);
        string list = File.ReadAllText(Path.Combine(BlankMapFiles.MapFolder, "../blanks.tsv"));
        foreach (BlankMap map in names.Select(BlankMapFiles.Map))
        {
            map.DrawnFor.Should().NotBeEmpty();
            list.Should().Contain($"{map.Blank.Name}\t{map.Blank.Sha256}\t");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_text_the_map_expects_is_printed_on_the_blank(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        WorkbookContents blank = WorkbookContents.Read(BlankMapFiles.Blank(map));

        map.Anchors.Should().NotBeEmpty();
        map.Anchors.Should().OnlyContain(anchor => Spaced(blank.Sheet(anchor.Sheet)![anchor.At]!.Text!) == anchor.Text);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_full_sample_changes_every_mapped_cell_and_no_other(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        byte[] blank = BlankMapFiles.Blank(map);

        FilledBlank filled = BlankFiller.Fill(map, blank, Samples[name]);

        filled.IsTheMappedBlank.Should().BeTrue();
        filled.Problems.Should().BeEmpty();
        byte[] copy = filled.Copies.Should().ContainSingle().Subject;
        HashSet<(string, string)> mapped = Mapped(map);
        IReadOnlyList<WorkbookDifference> changed = WorkbookComparer.Compare(blank, copy);
        mapped.Should().NotBeEmpty();
        changed.Select(difference => (difference.Sheet, difference.At ?? "the sheet")).Should().BeEquivalentTo(mapped);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Styles_print_setup_protection_and_every_other_part_stay_as_they_were(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        byte[] blank = BlankMapFiles.Blank(map);
        byte[] copy = BlankFiller.Fill(map, blank, Samples[name]).Copies[0];
        HashSet<(string, string)> mapped = Mapped(map);
        Dictionary<string, byte[]> before = WorkbookFiles.Parts(blank);
        Dictionary<string, byte[]> after = WorkbookFiles.Parts(copy);

        before.Should().NotBeEmpty();
        after.Keys.Should().BeEquivalentTo(before.Keys);
        HashSet<string> addresses = [.. mapped.Select(cell => cell.Item2)];
        string[] changed = [.. before.Keys.Where(part => !before[part].AsSpan().SequenceEqual(after[part]))];
        changed.Should().NotBeEmpty().And.OnlyContain(part => part.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal));
        foreach (string part in changed)
        {
            WithoutValues(after[part], addresses, before[part]).Should().Be(WithoutValues(before[part], addresses, before[part]), $"{part} may only differ in mapped values");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_cell_takes_the_value_the_data_has_for_it(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        byte[] copy = BlankFiller.Fill(map, BlankMapFiles.Blank(map), Samples[name]).Copies[0];
        WorkbookContents contents = WorkbookContents.Read(copy);

        (string Sheet, string At, string Value)[] expected = name == "sf5"
            ?
            [
                (map.Sheets[0].Name, "C7", "Invented Academy of Halimbawa"), (map.Sheets[0].Name, "A13", "999900000001"),
                (map.Sheets[0].Name, "B32", "BATANG, SUBOK 20 KATHA"), (map.Sheets[0].Name, "A34", "999900000501"),
                (map.Sheets[0].Name, "B59", "DALAGANG, SUBOK 526 KATHA"), (map.Sheets[0].Name, "A33", "20"),
                (map.Sheets[0].Name, "A61", "46"), (map.Sheets[0].Name, "M17", "101"), (map.Sheets[0].Name, "O32", "307"),
            ]
            :
            [
                ("Front", "G7", "HALIMBAWA"), ("Front", "M8", "999900000001"), ("Front", "E21", "Invented Academy 0"),
                ("Front", "AJ26", "76"), ("Front", "AJ68", "81"), ("Front", "AJ63", "86"), ("Front", "B36", "Invented Language 1"), ("Front", "AJ40", "80"),
                ("Back", "E3", "Invented Academy 2"), ("Back", "AJ8", "78"), ("Back", "E59", "Invented Academy 4"),
                ("Back", "AJ78", "84"), ("Front", "BB79", "8"), ("Back", "BB89", "11"),
            ];
        foreach ((string sheet, string at, string value) in expected)
        {
            string? found = contents.Sheet(sheet)![at]?.ToString();
            found.Should().Be(value, $"of {sheet}!{at}");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void An_open_part_stays_exactly_as_printed(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        byte[] blank = BlankMapFiles.Blank(map);
        byte[] copy = BlankFiller.Fill(map, blank, Samples[name]).Copies[0];

        map.Open.Should().NotBeEmpty();
        IReadOnlyList<WorkbookDifference> changed = WorkbookComparer.Compare(blank, copy);
        changed.Should().NotBeEmpty();
        changed.Should().NotContain(difference => map.Open.Any(open =>
            open.Sheet == difference.Sheet && CellRange.Parse(open.Range).Contains(CellAddress.Parse(difference.At!))));
    }

    [Fact]
    public void A_larger_section_gets_a_second_copy_with_the_totals_on_the_last()
    {
        BlankMap map = BlankMapFiles.Map("sf5");
        FilledBlank filled = BlankFiller.Fill(map, BlankMapFiles.Blank(map), SampleBlankData.Sf5(boys: 21));

        filled.Problems.Should().BeEmpty();
        filled.Copies.Should().HaveCount(2);
        SheetContents first = WorkbookContents.Read(filled.Copies[0]).Sheets[0];
        SheetContents second = WorkbookContents.Read(filled.Copies[1]).Sheets[0];
        first["A33"].Should().BeNull();
        second["A33"]!.Number.Should().Be(21);
        second["B13"]!.Text.Should().Be("BATANG, SUBOK 21 KATHA");
        second["B14"].Should().BeNull();
    }

    [Fact]
    public void A_sixth_school_year_is_reported_because_the_blank_has_five_places()
    {
        BlankMap map = BlankMapFiles.Map("sf10-jhs");

        FilledBlank filled = BlankFiller.Fill(map, BlankMapFiles.Blank(map), SampleBlankData.Sf10Jhs(records: 6));

        filled.Problems.Should().Contain(problem => problem.Kind == DrawProblemKind.TooManyItems && problem.Path == "records");
    }

    /// <summary>Worked out from the map alone, so a filler that writes elsewhere is caught.</summary>
    private static HashSet<(string, string)> Mapped(BlankMap map)
    {
        HashSet<(string, string)> cells = [];
        foreach (BlankSheet sheet in map.Sheets)
        {
            cells.UnionWith(sheet.Cells.Select(cell => (sheet.Name, cell.At)));
            foreach (BlockLayout block in sheet.Blocks)
            {
                cells.UnionWith(Enumerable.Range(0, block.ItemsPerPage).SelectMany(row => block.Cells.Select(cell => (sheet.Name, Down(cell.At, row)))));
            }
        }

        foreach (BlankRepeat repeat in map.Repeats)
        {
            cells.UnionWith(repeat.Places.SelectMany(place => repeat.Cells.Select(cell => (place.Sheet, Down(cell.At, place.RowsDown)))));
        }

        return cells;
    }

    private static string Down(string at, int rows) => CellAddress.Parse(at).Offset(0, rows).ToString();

    private static string Spaced(string text) => Regex.Replace(text, @"\s+", " ", RegexOptions.CultureInvariant).Trim();

    /// <summary>The sheet with every mapped cell emptied. A mapped cell the blank does not have at all is taken out.</summary>
    private static string WithoutValues(byte[] sheet, HashSet<string> mapped, byte[] blank)
    {
        static string At(XElement cell) => (string)cell.Attribute("r")!;
        static IEnumerable<XElement> Cells(XDocument document) => document.Descendants().Where(element => element.Name.LocalName == "c");
        HashSet<string> onBlank = [.. Cells(XDocument.Load(new MemoryStream(blank))).Select(At)];
        XDocument document = XDocument.Load(new MemoryStream(sheet), LoadOptions.PreserveWhitespace);
        foreach (XElement cell in Cells(document).Where(cell => mapped.Contains(At(cell))).ToList())
        {
            if (onBlank.Contains(At(cell)))
            {
                cell.RemoveNodes();
                cell.Attribute("t")?.Remove();
            }
            else
            {
                cell.Remove();
            }
        }

        return document.ToString(SaveOptions.DisableFormatting);
    }
}
