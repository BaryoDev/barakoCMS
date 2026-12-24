using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Documents;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>Fills the real enrollment form. The tests are skipped where the folder with the blanks is not there.</summary>
public sealed class OfficialDocumentTests
{
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    private static readonly DocumentMap Map = DocumentMap.Parse(File.ReadAllText(Path.Combine(BlankMapFiles.MapFolder, "../documents/beef.json")));

    [Fact]
    public void The_map_is_of_a_blank_the_fetch_script_knows()
    {
        File.ReadAllText(Path.Combine(BlankMapFiles.MapFolder, "../blanks.tsv")).Should().Contain($"{Map.Blank.Name}\t{Map.Blank.Sha256}\t");
        Map.Open.Should().NotBeEmpty();
    }

    [Fact]
    public void Every_field_stands_with_the_label_it_was_checked_against()
    {
        string file = Path.Combine(BlankMapFiles.PinFolder, "beef.tsv");
        string[] lines = [.. Map.Fields.Select(field => $"{field.Kind} {field.At}{(field.Kind == DocumentFieldKind.Tick ? $" box {field.Nth} is {field.Is}" : "")}\t{field.Bind}\t{field.Label}{(field.After is null ? "" : $" (after: {field.After})")}")];
        if (Environment.GetEnvironmentVariable("PHSCHOOL_WRITE_PINS") == "1")
        {
            File.WriteAllLines(file, lines);
        }

        lines.Should().NotBeEmpty();
        lines.Should().Equal(File.ReadAllLines(file));
    }

    [Fact]
    public void Every_field_of_the_map_gets_its_value_and_every_box_its_mark()
    {
        FilledDocument filled = DocumentFiller.Fill(Map, Blank(), SampleEnrollmentData.Beef(everyBox: true));

        filled.Problems.Should().BeEmpty();
        filled.IsTheMappedBlank.Should().BeTrue();
        XElement[] before = Paragraphs(Blank());
        XElement[] after = Paragraphs(filled.File);
        after.Should().HaveSameCount(before);
        HashSet<int> changed = [.. Enumerable.Range(0, before.Length).Where(i => Own(before[i]) != Own(after[i]))];
        int[] ticked = [.. Map.Fields.Where(field => field.Kind == DocumentFieldKind.Tick).Select(field => field.At)];
        ticked.Should().NotBeEmpty();
        changed.Should().Contain(ticked).And.Contain(Map.Fields.Select(field => field.At));
        changed.Should().BeSubsetOf(Map.Fields.SelectMany(field => Enumerable.Range(field.At, Math.Max(1, field.Count))));
        string.Concat(ticked.Distinct().Select(at => Own(after[at]))).Should().NotContain("\u25A1");
    }

    [Theory]
    [InlineData(37, 12, "999900000001")]
    [InlineData(50, 20, "DELA HALIMBAWA")]
    [InlineData(71, 10, "02/03/2014")]
    [InlineData(89, 20, "MARIA SUBOK")]
    [InlineData(110, 20, "KATHAÑG")]
    [InlineData(139, 9, "II")]
    [InlineData(234, 6, "999998")]
    public void A_name_or_number_has_one_letter_in_each_box(int at, int boxes, string expected)
    {
        XElement[] after = Paragraphs(DocumentFiller.Fill(Map, Blank(), SampleEnrollmentData.Beef()).File);

        string.Concat(after[at..(at + boxes)].Select(box => Own(box) switch { "" => "_", "\u00A0 " => " ", string letter => letter.Trim() })).Should().Be(expected.PadRight(boxes, '_'));
    }

    [Fact]
    public void The_widest_letter_is_drawn_in_its_box_whatever_fonts_the_computer_has()
    {
        // The parts of the font size that Arial, and each font made to replace it, take. No other letter is wider than O.
        double Width(string text) => text.Sum(letter => letter switch { '\u00A0' => 0.278, 'W' => 0.944, 'M' => 0.833, _ => 0.778 });
        FilledDocument filled = DocumentFiller.Fill(Map, Blank(), SampleEnrollmentData.Beef());
        XElement[] letters = [.. Map.Fields.Where(field => field.Kind == DocumentFieldKind.Boxes)
            .SelectMany(field => Paragraphs(filled.File)[field.At..(field.At + field.Count)]).SelectMany(Added)];

        letters.Should().HaveCountGreaterThan(50);
        foreach (XElement letter in letters)
        {
            double width = (double)letter.Ancestors(Word + "tc").First().Element(Word + "tcPr")!.Element(Word + "tcW")!.Attribute(Word + "w")! / 20;
            ((string?)letter.Element(Word + "rPr")!.Element(Word + "rFonts")?.Attribute(Word + "ascii")).Should().Be("Arial");
            ((double)letter.Element(Word + "rPr")!.Element(Word + "sz")!.Attribute(Word + "val")! / 2 * Width(letter.Element(Word + "t")!.Value)).Should().BeLessThan(width - 1);
        }

        filled.PrintNote.Should().Contain("Arial Narrow");
    }

    [Theory]
    [InlineData(5, "Municipality/City|BAYAN 2")]
    [InlineData(10, "Country|PHILIPPINES")]
    [InlineData(23, "\u25A1 No 2. Returning (Balik-Aral) \u25A1 Yes \u25A0 No")]
    [InlineData(35, "PSA Birth Certificate No. (if available upon registration) 0000-SUBOK-0  Learner Reference No. (LRN) Last Name Birthdate (mm/dd/yyyy)")]
    [InlineData(86, "Sex \u25A1 Male")]
    [InlineData(87, "\u25A0 Female")]
    [InlineData(134, "\u25A1 No If Yes, please specify: INVENTED PEOPLE")]
    [InlineData(156, "Municipality/City|BAYAN 1")]
    [InlineData(206, "Last Name|HALIMBAWA")]
    [InlineData(208, "First Name|INA")]
    [InlineData(230, "Last Grade Level Completed GRADE 6 Last School Year Completed 2026-2027")]
    [InlineData(232, "Last School Attented INVENTED ELEMENTARY SCHOOL School ID")]
    [InlineData(243, "Semester \u25A0 1st Sem \u25A1 2nd Sem")]
    [InlineData(260, "\u25A0 Blended")]
    public void A_value_stands_with_its_label(int at, string expected)
    {
        XElement[] after = Paragraphs(DocumentFiller.Fill(Map, Blank(), SampleEnrollmentData.Beef()).File);

        Own(after[at]).Should().Be(expected);
    }

    [Fact]
    public void Without_the_values_the_copy_is_the_blank_in_every_part()
    {
        byte[] blank = Blank();
        Dictionary<string, byte[]> before = WorkbookFiles.Parts(blank);
        Dictionary<string, byte[]> after = WorkbookFiles.Parts(DocumentFiller.Fill(Map, blank, SampleEnrollmentData.Beef()).File);

        after.Keys.Should().BeEquivalentTo(before.Keys);
        string[] changed = [.. before.Keys.Where(part => !before[part].AsSpan().SequenceEqual(after[part]))];
        changed.Should().Equal(["word/document.xml", "docProps/custom.xml", "docProps/app.xml", "docProps/core.xml"], because: "nothing else holds a value or a person");
        foreach (string part in changed[1..])
        {
            ExpectedPart.IsAsExpected(part, before[part], after[part], clears: false).Should().BeTrue();
        }

        Added(Load(before[changed[0]])).Should().BeEmpty("the test tells what was added by its format");
        XDocument copy = Load(after[changed[0]]);
        XElement[] added = [.. Added(copy)];
        added.Should().HaveCountGreaterThan(80);
        added.Remove();
        string[] beside = [.. Map.Fields.Where(field => field.Kind == DocumentFieldKind.After)
            .Select(field => " " + ((FormText)SampleEnrollmentData.Beef().Find(field.Bind)!).Value.ToUpperInvariant())];
        XElement[] texts = [.. copy.Descendants(Word + "t").Where(text => beside.Contains(text.Value))];
        texts.Should().HaveSameCount(beside);
        texts.Remove();
        copy.ToString(SaveOptions.DisableFormatting).Replace('\u25A0', '\u25A1').Should().Be(Load(before[changed[0]]).ToString(SaveOptions.DisableFormatting));
    }

    [Fact]
    public void The_same_blank_saved_again_is_filled_because_it_prints_the_same_and_hides_nothing()
    {
        FilledDocument filled = DocumentFiller.Fill(Map with { Blank = Map.Blank with { Sha256 = "another" } }, Blank(), SampleEnrollmentData.Beef());

        filled.IsTheMappedBlank.Should().BeFalse();
        filled.Problems.Should().BeEmpty();
    }

    [Fact]
    public void A_filled_form_is_not_filled_again()
    {
        byte[] copy = DocumentFiller.Fill(Map, Blank(), SampleEnrollmentData.Beef()).File;

        Action fill = () => DocumentFiller.Fill(Map, copy, SampleEnrollmentData.Beef());

        fill.Should().Throw<WorkbookException>().And.Message.Should().NotContainAny("HALIMBAWA", "Maria", "9999");
    }

    private static byte[] Blank() => BlankMapFiles.Blank(Map.Blank);

    /// <summary>The runs in the size this system writes in, which the blank does not use.</summary>
    private static IEnumerable<XElement> Added(XContainer document) => document.Descendants(Word + "r")
        .Where(run => (string?)run.Element(Word + "rPr")?.Element(Word + "sz")?.Attribute(Word + "val") is "18" or "16" && (string?)run.Element(Word + "rPr")?.Element(Word + "b")?.Attribute(Word + "val") == "0");

    private static XElement[] Paragraphs(byte[] file) => [.. Load(WorkbookFiles.Parts(file)["word/document.xml"]).Descendants(Word + "p")];

    /// <summary>The text of a paragraph without the text boxes on it, with a bar for a line break.</summary>
    private static string Own(XElement paragraph) => string.Concat(paragraph.Elements(Word + "r").Elements()
        .Select(piece => piece.Name.LocalName switch { "t" => piece.Value, "tab" => " ", "br" => "|", _ => "" }));

    private static XDocument Load(byte[] part) => XDocument.Load(new MemoryStream(part), LoadOptions.PreserveWhitespace);
}
