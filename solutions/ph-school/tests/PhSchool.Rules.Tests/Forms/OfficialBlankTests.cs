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
public sealed class OfficialBlankTests(FullSamples samples) : IClassFixture<FullSamples>
{
    private static readonly string[] OfOneSection = ["adviser", "course", "gradeLevel", "section", "trackStrand"];

    internal static readonly Dictionary<string, FormObject> Samples = new()
    {
        ["sf1-shs"] = SampleShsData.Sf1().Without("schoolHead"),
        ["sf2-shs"] = SampleBlankData.Sf2Shs(),
        ["sf3-shs"] = SampleShsData.Sf3().Without("schoolHead"),
        ["sf4-shs"] = SampleShsData.Sf4().Without(OfOneSection),
        ["sf5a-shs"] = SampleShsData.Sf5A(),
        ["sf5b-shs"] = SampleShsData.Sf5B().Without("gradeLevel"),
        ["sf6-shs"] = SampleShsData.Sf6().Without(OfOneSection),
        ["sf7-shs"] = SampleShsData.Sf7().Without(OfOneSection),
        ["sf10-shs"] = SampleShsData.Sf10(),
        ["sf5"] = SampleBlankData.Sf5(),
        ["sf5k"] = SampleBlankData.Sf5Kinder(),
        ["sf6"] = SampleBlankData.Sf6(),
        ["sf8"] = SampleBlankData.Sf8(),
        ["sf10-es"] = SampleBlankData.Sf10Elementary(),
        ["sf10-jhs"] = SampleBlankData.Sf10Jhs(),
        ["sf10-sshs-2026"] = SampleBlankData.Sf10StrengthenedShs(),
        ["lis-private-2015"] = SampleSchoolData.LisRegistry(),
    };

    // The place of the sheet in the map, the cell and its text.
    private static readonly Dictionary<string, string[]> ExpectedCells = new()
    {
        ["sf5"] =
        [
            "0|C7|Invented Academy of Halimbawa", "0|A13|999900000001", "0|B32|BATANG, SUBOK 20 KATHA", "0|A34|999900000501",
            "0|B59|DALAGANG, SUBOK 526 KATHA", "0|A33|20", "0|A61|46", "0|M17|101", "0|O32|307",
        ],
        ["lis-private-2015"] =
        [
            "0|B5|Region X", "0|B6|Halimbawa City", "0|B7|999999", "0|B8|Invented Academy", "0|A11|999900000001", "0|B50|HALIMBAWA 40", "0|F11|F", "0|G11|2014-01-02", "0|H50|Grade 7", "0|J11|2027-06-07",
            "0|K11|Lalawigan", "0|L11|Sample Town", "0|M50|Halimbawa", "0|N11|LOLA B. SUBOK", "0|O50|RELATIVE", "0|P50|N",
        ],
        ["sf2-shs"] =
        [
            "0|F3|Invented Academy", "0|F10|1", "0|L10|6", "0|AQ10|30", "0|C12|BATANG, SUBOK 1 KATHA", "0|AQ28|x", "0|C30|DALAGANG, SUBOK 501 KATHA", "0|C56|DALAGANG, SUBOK 527 KATHA",
            "0|F29|0", "0|AQ58|89", "0|AT57|1002", "0|AW62|10", "0|AY74|2021", "0|AU61|21",
        ],
        ["sf1-shs"] =
        [
            "0|A11|999900000001", "0|C50|BATANG, SUBOK 40 K.", "0|A52|999900000501", "0|C91|DALAGANG, SUBOK 540 K.", "0|H12|01/03/2010", "0|R12|Sample Town", "0|X91|INA K. HALIMB",
            "0|A51|40", "0|A93|42", "0|U97|42", "0|W99|44", "0|Y96|GURO A. HALIMBAWA", "0|Y99|Beginning of the Semester Date: 06/07/2027", "0|AD99|End of the Semester Date: 10/08/2027",
        ],
        ["sf3-shs"] =
        [
            "0|D10|Invented Book 1", "0|Z10|Invented Book 10", "0|B13|BATANG, SUBOK 1 K.", "0|B91|DALAGANG, SUBOK 538 K.", "0|D13|6/7", "0|AA52|FM", "0|X91|10/15", "0|D53|1", "0|AA93|32", "0|T95|GURO A. HALIMBAWA",
        ],
        ["sf4-shs"] =
        [
            "0|AW6|August", "0|B22|Strand 11", "0|C12|100", "0|F13|30", "0|K34|32", "0|D23|301", "0|E36|502", "0|L12|0", "0|T12|4", "0|BD36|8", "0|AA41|PUNONG B. HALIMBAWA",
        ],
        ["sf5a-shs"] =
        [
            "0|B13|1", "0|B43|31", "0|C45|999900000501", "0|D66|DALAGANG, SUBOK 522 K.", "0|N13|COMPLETE", "0|O66|REGULAR", "0|R15|1", "0|T23|8", "0|S28|9", "0|Q52|GURO A. HALIMBAWA", "0|Q59|PUNONG B. HALIMBAWA",
        ],
        ["sf5b-shs"] =
        [
            "0|A43|29", "0|B15|999900000001", "0|C65|DALAGANG, SUBOK 521 K.", "0|S65|Y", "0|T15|NC II 1", "0|X17|1", "0|Z25|5", "0|Y31|5", "0|Z34|9", "0|W47|GURO A. HALIMBAWA", "0|W54|PUNONG B. HALIMBAWA",
        ],
        ["sf6-shs"] =
        [
            "0|A13|Invented Strand 1", "0|A32|Invented Strand 9", "0|D13|10", "0|U20|87", "0|H33|212", "0|U34|227", "0|D36|PUNONG B. HALIMBAWA",
        ],
        ["sf7-shs"] =
        [
            "0|A12|Invented Teacher 1", "0|I15|14", "0|T14|23", "0|B19|GURO 1 SUBOK HALIMBAWA", "0|B104|GURO 6 SUBOK HALIMBAWA", "0|M20|Invented Subject 1", "0|M117|Invented Subject 16", "0|R33|221", "0|R119|222", "0|R35|301",
            "0|R120|306", "0|R130|08/09/2027", "0|P132|School Form 7, Page 1 of 1",
        ],
        ["sf10-shs"] =
        [
            "0|C9|999900000003", "0|S13|\u2044", "0|E23|Invented Academy 0", "0|E66|Invented Academy 1", "1|E4|Invented Academy 2", "1|E46|Invented Academy 3", "0|I31|Invented Subject 1", "0|I85|Invented Subject 32", "1|I11|Invented Subject 41",
            "1|I65|Invented Subject 72", "0|BK66|2ND", "0|E45|Sample remark", "0|F88|Sample remark", "1|F68|Sample remark", "0|A92|GURO A. HALIMBAWA", "0|AY58|81", "0|AT104|74", "1|J86|GURO E. HALIMBAWA", "1|BA46|2026-2027",
            "1|A94|PUNONG B. HALIMBAWA", "2|C27|Invented Substitution 2", "2|C47|Invented Specialized Subject 9", "2|C52|Invented Other Subject 3",
        ],
        ["sf5k"] =
        [
            "0|D4|Invented Academy", "0|B15|999900000001", "0|C44|BATANG, SUBOK 19 KATHA", "0|C45|BATANG, SUBOK 20 KATHA", "0|A53|28", "0|J53|Grade One Ready",
            "0|C59|DALAGANG, SUBOK 501 KATHA", "0|G78|96", "0|A88|23", "0|A91|51", "0|R14|1011", "0|T38|2016", "0|S41|1017",
        ],
        ["sf6"] =
        [
            "0|D7|Invented Academy of Halimbawa", "0|C11|100", "0|E11|2100", "0|F12|201", "0|M15|1403", "0|T24|2607", "0|U26|708", "0|W26|2708", "0|C29|PUNONG B. HALIMBAWA",
        ],
        ["sf8"] =
        [
            "0|E5|Invented Academy", "0|B12|999900000001", "0|C56|BATANG, SUBOK 45", "0|C65|DALAGANG, SUBOK 501", "0|C108|DALAGANG, SUBOK 544",
            "0|G12|01/02/2014", "0|I13|42.5", "0|C114|0", "0|I115|25", "0|N116|50", "0|A119|08/09/2027",
        ],
        ["sf10-es"] =
        [
            "0|E9|HALIMBAWA", "0|J10|999900000002", "0|D23|Invented Academy 0", "0|X23|Invented Academy 1", "0|D52|Invented Academy 2", "0|X52|Invented Academy 3",
            "0|P30|75", "0|AT44|90", "0|P60|77", "0|AT74|92", "0|P45|80", "0|AT75|83", "0|G47|Conducted from: 04/05/2028 to 05/06/2028", "0|AA77|Conducted from: 04/05/2031 to 05/06/2031",
            "1|B3|School: Invented Academy 4", "1|S32|School: Invented Academy 7", "1|B4|District: Sample I Division: Halimbawa", "1|S34|Classified as Grade: 8 Section: Ilang",
            "1|L10|79", "1|AG53|96", "1|AG54|87", "1|W56|Date Conducted: 04/05/2035 to 05/06/2035", "1|AH62|1", "1|AH76|3",
        ],
        ["sf10-sshs-2026"] =
        [
            "0|C8|999900000003", "0|C22|Invented Academy 0", "0|C61|Invented Academy 1", "1|C3|Invented Academy 2", "1|C38|Invented Academy 3", "0|D41|Invented Elective 7",
            "0|D74|Invented Elective 11", "1|D18|Invented Elective 30", "1|D53|Invented Elective 40", "0|D58|GURO E. HALIMBAWA", "0|D97|GURO E. HALIMBAWA", "0|S62|2027-2028", "1|S39|2028-2029", "0|R53|71", "1|S68|84",
            "2|D31|Invented Academic Elective 15", "2|D34|Invented TechPro Elective 1", "2|H61|2", "1|W95|04/05/2029",
        ],
        ["sf10-jhs"] =
        [
            "0|G7|HALIMBAWA", "0|M8|999900000001", "0|E21|Invented Academy 0", "0|AJ26|76", "0|AJ68|81", "0|AJ63|86", "0|B36|Invented Language 1", "0|AJ40|80",
            "1|E3|Invented Academy 2", "1|AJ8|78", "1|E59|Invented Academy 4", "1|AJ78|84", "0|BB79|8", "1|BB89|11",
        ],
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
    public void The_limits_leave_room_for_a_blank_twice_as_involved(string name)
    {
        WorkbookLimits all = WorkbookLimits.Default;
        WorkbookLimits half = all with { MaxDepth = all.MaxDepth / 2, MaxAttributes = all.MaxAttributes / 2, MaxNamespaces = all.MaxNamespaces / 2, MaxMerges = all.MaxMerges / 2 };

        BlankScan.Read(samples.Of(name).Blank, half).Should().NotBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_text_the_map_expects_is_printed_on_the_blank(string name)
    {
        FullSample sample = samples.Of(name);

        sample.Map.Anchors.Should().NotBeEmpty();
        sample.Map.Anchors.Should().OnlyContain(anchor => Spaced(sample.Before.Sheet(anchor.Sheet)![anchor.At]!.Text!) == anchor.Text);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_full_sample_changes_every_mapped_and_cleared_cell_and_no_other(string name)
    {
        FullSample sample = samples.Of(name);
        BlankMap map = sample.Map;
        FilledBlank filled = sample.Filled;

        filled.Problems.Should().BeEmpty();
        filled.Copies.Should().ContainSingle();
        HashSet<(string, string)> expected = Mapped(map);
        expected.Should().NotBeEmpty();
        Func<string, string> label = Labels(sample.Blank);
        expected.UnionWith(HeldInClearedCells(map, sample.Before, label));
        expected.UnionWith(MergedRows(map));
        (string, string)[] changed = [.. sample.Differences.Select(difference => (label(difference.Sheet), difference.At ?? "the sheet"))];
        changed.Where(cell => !expected.Contains(cell)).Should().BeEmpty();
        expected.Except(changed).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Styles_print_setup_protection_and_every_other_part_stay_as_they_were(string name)
    {
        FullSample sample = samples.Of(name);
        BlankMap map = sample.Map;
        Dictionary<string, byte[]> before = WorkbookFiles.Parts(sample.Blank);
        Dictionary<string, byte[]> after = WorkbookFiles.Parts(sample.Copy);

        after.Keys.Should().BeEquivalentTo(before.Keys);
        string[] changed = [.. before.Keys.Where(part => !before[part].AsSpan().SequenceEqual(after[part]))];
        changed.Should().NotBeEmpty();
        foreach (string part in changed)
        {
            // Cleared cells are on one sheet and mapped cells on others, so an address of one is looser than needed on the other.
            bool same = part.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal)
                ? WithoutValues(after[part], map, before[part]) == WithoutValues(before[part], map, before[part])
                : ExpectedPart.IsAsExpected(part, before[part], after[part], clears: map.Clear.Count > 0);
            same.Should().BeTrue($"{part} may only differ in mapped, cleared and personal values");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Nothing_is_left_in_a_copy_that_nobody_looked_at(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        byte[] blank = BlankMapFiles.Blank(map);

        FillOptions options = new()
        {
            Clear = [.. map.Clear.Select(cells => new CellsToClear(cells.Sheet, CellRange.Parse(cells.Range)))],
            StripPersonalProperties = true,
        };
        BlankScan.NotReviewed(map, TemplateFiller.Fill(blank, [], options).File).Should().BeEmpty();
        BlankScan.Read(samples.Of(name).Copy).Should().NotContain(finding =>
            finding.Kind == FindingKind.PersonalProperty || finding.Kind == FindingKind.SavedPath || finding.Kind == FindingKind.SavedResultOnHiddenSheet);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_official_file_saved_again_is_refused(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        byte[] savedAgain = WorkbookFiles.Zip(WorkbookFiles.Parts(BlankMapFiles.Blank(map)));

        Action fill = () => BlankFiller.Fill(map, savedAgain, Samples[name]);

        WorkbookContents.Read(savedAgain).Sheets.Should().NotBeEmpty("the file itself is whole");
        fill.Should().Throw<WorkbookException>().WithMessage(BlankFile.NotTheOriginal + "*");
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_cell_the_map_clears_or_calls_reviewed_holds_something(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        byte[] blank = BlankMapFiles.Blank(map);
        HashSet<(string?, string)> found = [.. BlankScan.Read(blank).SelectMany(finding => finding.Sheet is null || !CellRange.TryParse(finding.Place, out CellRange cells)
            ? [((string?)finding.Sheet, finding.Place)]
            : cells.Cells().Select(cell => ((string?)finding.Sheet, cell.ToString())))];

        found.Should().NotBeEmpty();
        (string?, string)[] listed =
        [
            .. map.Clear.SelectMany(clear => CellRange.Parse(clear.Range).Cells().Select(cell => ((string?)clear.Sheet, cell.ToString()))),
            .. map.Reviewed.SelectMany(reviewed => reviewed.Sheet is null || !CellRange.TryParse(reviewed.Place.Split(' ')[0], out _)
                ? [(reviewed.Sheet, reviewed.Place)]
                : reviewed.Place.Split(' ').SelectMany(place => CellRange.Parse(place).Cells()).Select(cell => ((string?)reviewed.Sheet, cell.ToString()))),
        ];
        listed.Except(found).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_cell_takes_the_value_the_data_has_for_it(string name)
    {
        FullSample sample = samples.Of(name);

        string[] expected = ExpectedCells[name];
        expected.Should().NotBeEmpty();
        foreach ((string sheet, string at, string value) in expected.Select(cell => cell.Split('|')).Select(cell => (sample.Map.Sheets[int.Parse(cell[0], CultureInfo.InvariantCulture)].Name, cell[1], cell[2])))
        {
            string? found = sample.After.Sheet(sheet)![at]?.ToString();
            found.Should().Be(value, $"of {sheet}!{at}");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_learner_has_as_much_room_for_a_value_as_the_first(string name)
    {
        FullSample sample = samples.Of(name);

        List<string> narrower = [];
        foreach ((BlankSheet sheet, BlockLayout block) in sample.Map.Sheets.SelectMany(sheet => sheet.Blocks.Select(block => (sheet, block))))
        {
            SheetContents contents = sample.After.Sheet(sheet.Name)!;
            block.ItemsPerPage.Should().BeGreaterThan(1);
            narrower.AddRange(block.Cells.SelectMany(cell => Enumerable.Range(1, block.ItemsPerPage - 1).Select(item => Down(cell.At, item * block.RowsPerItem))
                .Where(at => RoomAt(contents, at) < RoomAt(contents, cell.At) - 0.5)
                .Select(at => $"{sheet.Name}!{at}")));
        }

        narrower.Should().BeEmpty();
    }

    private static double RoomAt(SheetContents sheet, string at)
    {
        CellAddress cell = CellAddress.Parse(at);
        CellRange whole = sheet.Merges.FirstOrDefault(merge => merge.Contains(cell), new CellRange(cell, cell));
        return Enumerable.Range(whole.From.Column, whole.To.Column - whole.From.Column + 1).Sum(sheet.WidthOf);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void An_open_part_stays_exactly_as_printed(string name)
    {
        FullSample sample = samples.Of(name);

        sample.Map.Open.Should().NotBeEmpty();
        sample.Differences.Should().NotBeEmpty();
        sample.Differences.Should().NotContain(difference => sample.Map.Open.Any(open =>
            open.Sheet == difference.Sheet && CellRange.Parse(open.Range).Intersects(CellRange.Parse(difference.At!))));
    }

    [Theory]
    [InlineData("sf10-es", "Front!K30:O45 Front!AJ30:AS45 Front!K60:O75 Front!AJ60:AS75 Back!H10:K25 Back!AB10:AF25 Back!H39:K54 Back!AB39:AF54")]
    [InlineData("sf10-jhs", "Front!U26:AI39 Front!U54:AI67 Back!U8:AI21 Back!U36:AI49")]
    [InlineData("sf10-shs", "FRONT!AT31:BC42 FRONT!AT74:BC85 BACK!AT11:BC22 BACK!AT54:BC65")]
    [InlineData("sf10-sshs-2026", "FRONT!R28:S41 FRONT!R67:S80 BACK!R9:S18 BACK!R44:S53")]
    public void The_quarters_of_a_permanent_record_are_open_until_three_terms_have_a_place(string name, string quarters)
    {
        BlankMap map = BlankMapFiles.Map(name);

        map.Open.Select(open => $"{open.Sheet}!{open.Range}").Should().Contain(quarters.Split(' '));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_date_without_its_year_is_told_and_no_other_value(string name)
    {
        FullSample sample = samples.Of(name);
        HashSet<(string, string)> withoutYear = [.. sample.Map.Sheets.SelectMany(sheet => sheet.Blocks.SelectMany(block => block.Cells
            .Where(cell => cell.DateFormat == "M/d")
            .SelectMany(cell => Enumerable.Range(0, block.ItemsPerPage).Select(item => (sheet.Name, Down(cell.At, item * block.RowsPerItem))))))];

        withoutYear.Should().HaveCount(name == "sf3-shs" ? 1560 : 0);
        ChangedCells[] shorter = [.. sample.Filled.Changed.Except(sample.Map.Merge)];
        HashSet<(string, string)> told = [.. Mapped(sample.Map).Where(cell => shorter.Any(cells => cells.Sheet == cell.Item1 && CellRange.Parse(cells.Range).Contains(CellAddress.Parse(cell.Item2))))];
        told.SetEquals(withoutYear).Should().BeTrue();
        sample.Filled.Changed.Should().Equal(sample.Map.Merge.Concat(sample.Map.Shorten));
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
                cells.UnionWith(Enumerable.Range(0, block.ItemsPerPage).SelectMany(item => block.Cells.Select(cell => (sheet.Name, Down(cell.At, item * block.RowsPerItem)))));
            }
        }

        foreach (BlankRepeat repeat in map.Repeats)
        {
            cells.UnionWith(repeat.Places.SelectMany(place => repeat.Cells.Select(cell => (place.Sheet, Down(cell.At, place.RowsDown)))));
        }

        return cells;
    }

    private static IEnumerable<(string, string)> MergedRows(BlankMap map) => map.Merge.SelectMany(rows =>
    {
        CellRange range = CellRange.Parse(rows.Range);
        return Enumerable.Range(range.From.Row, range.To.Row - range.From.Row + 1)
            .Select(row => (rows.Sheet, new CellRange(new CellAddress(range.From.Column, row), new CellAddress(range.To.Column, row)).ToString()));
    });

    /// <summary>The cells the map clears, by address on the whole workbook, with the mapped ones.</summary>
    private static HashSet<string> Addresses(BlankMap map) =>
        [.. Mapped(map).Select(cell => cell.Item2), .. map.Clear.SelectMany(clear => CellRange.Parse(clear.Range).Cells()).Select(cell => cell.ToString())];

    private static IEnumerable<(string, string)> HeldInClearedCells(BlankMap map, WorkbookContents blank, Func<string, string> label) =>
        map.Clear.SelectMany(clear => CellRange.Parse(clear.Range).Cells()
            .Where(blank.Sheets.Single(sheet => label(sheet.Name) == clear.Sheet).Cells.ContainsKey)
            .Select(cell => (clear.Sheet, cell.ToString())));

    /// <summary>A hidden sheet by its position, so that a failing test never prints its name.</summary>
    private static Func<string, string> Labels(byte[] file)
    {
        XDocument workbook = XDocument.Load(new MemoryStream(WorkbookFiles.Parts(file)["xl/workbook.xml"]));
        XElement[] sheets = [.. workbook.Descendants().Where(element => element.Name.LocalName == "sheet")];
        Dictionary<string, string> hidden = sheets.Index()
            .Where(sheet => (string?)sheet.Item.Attribute("state") is "hidden" or "veryHidden")
            .ToDictionary(sheet => (string)sheet.Item.Attribute("name")!, sheet => $"#{sheet.Index + 1}");
        return name => hidden.GetValueOrDefault(name, name);
    }

    private static string Down(string at, int rows) => CellAddress.Parse(at).Offset(0, rows).ToString();

    private static string Spaced(string text) => Regex.Replace(text, @"\s+", " ", RegexOptions.CultureInvariant).Trim();

    /// <summary>
    /// The sheet with every mapped or cleared cell emptied, without the cells the map merges, the links it clears
    /// and the stored results of formulas.
    /// A mapped cell the blank does not have at all is taken out. The spans of a row say which columns it uses, and such a cell changes them.
    /// </summary>
    private static string WithoutValues(byte[] sheet, BlankMap map, byte[] blank)
    {
        HashSet<string> mapped = Addresses(map);
        HashSet<string> merged = [.. MergedRows(map).Select(row => row.Item2)];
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

        document.Descendants().Where(element => element.Name.LocalName == "row").Attributes("spans").Remove();
        foreach (XElement formula in document.Descendants().Where(element => element.Name.LocalName == "f").ToList())
        {
            formula.Parent!.Elements().Where(element => element.Name.LocalName == "v").Remove();
            formula.Parent.Attribute("t")?.Remove();
        }

        document.Descendants().Where(element => element.Name.LocalName == "mergeCell" && merged.Contains((string)element.Attribute("ref")!)).ToList().ForEach(merge => merge.Remove());
        document.Descendants().Where(element => element.Name.LocalName == "mergeCells").Attributes("count").Remove();
        document.Descendants().Where(element => element.Name.LocalName == "hyperlink" && map.Clear.Any(clear => clear.Range == (string?)element.Attribute("ref"))).ToList().ForEach(link => link.Remove());
        document.Descendants().Where(element => element.Name.LocalName == "hyperlinks" && !element.HasElements).ToList().ForEach(links => links.Remove());
        return document.ToString(SaveOptions.DisableFormatting);
    }
}
