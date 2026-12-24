using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>What makes a file no blank, or not one to trust, and how a problem names its place.</summary>
public sealed class BlankCheckTests
{
    private const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private static readonly FormObject One = BlankFillerTests.Data(years: 0);

    [Fact]
    public void Each_name_that_does_not_fit_is_reported_at_its_own_row_and_copy()
    {
        FormObject data = Object(("school", Text("X")), ("years", List([])), ("learners", List(new[] { "short", "much too long 2", "short", "short", "much too long 5" }
            .Select(name => (FormData)Object(("name", Text(name)))))));

        FilledBlank filled = BlankFiller.Fill(BlankFillerTests.Map(), BlankFillerTests.Blank, data);

        filled.Problems.Should().Equal(
            new DrawProblem(DrawProblemKind.DoesNotFit, "Form", "A21", "name", 1),
            new DrawProblem(DrawProblemKind.DoesNotFit, "Form", "A20", "name", 3));
    }

    [Fact]
    public void The_official_form_names_the_row_and_the_copy_of_each_long_name()
    {
        BlankMap map = BlankMapFiles.Map("sf5");
        FormObject data = SampleBlankData.Sf5(boys: 23);
        FormData[] boys = [.. ((FormList)data.Find("boys")!).Items.Select((boy, i) => i is 9 or 22
            ? Object([.. ((FormObject)boy).Fields.Select(field => (field.Key, field.Key == "name" ? Text(new string('W', 80)) : field.Value))])
            : boy)];

        FilledBlank filled = BlankFiller.Fill(map, BlankMapFiles.Blank(map), Object([.. data.Fields.Select(field => (field.Key, field.Key == "boys" ? List(boys) : field.Value))]));

        filled.Problems.Select(problem => (problem.Kind, problem.At, problem.Copy)).Should().Equal((DrawProblemKind.DoesNotFit, "B22", 1), (DrawProblemKind.DoesNotFit, "B15", 2));
    }

    [Fact]
    public void A_value_the_form_has_no_box_for_is_reported_by_its_path_only()
    {
        FormObject data = Object([.. One.Fields.Where(field => field.Key != "learners").Select(field => (field.Key, field.Value)),
            ("learners", List([Object(("name", Text("A")), ("nameExtension", FormData.Blank)), Object(("name", Text("B")), ("nameExtension", Text("III")))]))]);

        FilledBlank filled = BlankFiller.Fill(BlankFillerTests.Map(), BlankFillerTests.Blank, data);

        filled.Problems.Should().Equal(new DrawProblem(DrawProblemKind.NoBox, "", "", "learners.*.nameExtension"));
    }

    [Fact]
    public void The_older_permanent_record_says_it_has_no_box_for_a_name_extension()
    {
        BlankMap map = BlankMapFiles.Map("sf10-shs");
        FormObject data = SampleShsData.Sf10();
        FormObject learner = (FormObject)data.Find("learner")!;
        FormObject changed = Object([.. data.Fields.Where(field => field.Key != "learner").Select(field => (field.Key, field.Value)),
            ("learner", Object([.. learner.Fields.Select(field => (field.Key, field.Value)), ("nameExtension", Text("III"))]))]);

        BlankFiller.Fill(map, BlankMapFiles.Blank(map), changed).Problems.Should().Equal(new DrawProblem(DrawProblemKind.NoBox, "", "", "learner.nameExtension"));
    }

    [Theory]
    [InlineData("""<row r="21"><c r="A21" t="inlineStr"><is><t>LEFTOVER</t></is></c></row>""", "A21")]
    [InlineData("""<row r="13"><c r="C13"><v>4321</v></c></row>""", "C13")]
    [InlineData("""<row r="20"><c r="A20"><f>1+1</f></c></row>""", "A20")]
    [InlineData("""<row r="21"><c r="A21"><f>1+1</f><v>2</v></c></row>""", "A21")]
    public void Something_left_in_a_row_this_list_does_not_reach_is_refused_in_any_version(string left, string at)
    {
        byte[] used = BlankFillerTests.Sheet(more: left);
        BlankMap map = BlankFillerTests.Map() with { Formulas = [new CellsWithFormulas("Form", "A20:A21")] };

        foreach (BlankMap version in new[] { map, map with { Blank = map.Blank with { Sha256 = Convert.ToHexString(SHA256.HashData(used)) } } })
        {
            Action fill = () => BlankFiller.Fill(version, used, BlankFillerTests.Data(years: 0, learners: 0));

            fill.Should().Throw<WorkbookException>().WithMessage($"The blank is not blank.*Form!{at}*").Which.Message.Should().NotContainAny("LEFTOVER", "4321");
        }
    }

    [Theory]
    [InlineData("Page ____ of ___", true)]
    [InlineData(" ", true)]
    [InlineData("Page 4 of ___", false)]
    [InlineData("LEFTOVER", false)]
    public void An_open_cell_of_another_version_may_hold_only_what_the_blank_prints(string text, bool accepted)
    {
        BlankMap map = BlankFillerTests.Map("""{ "sheet": "Form", "range": "E30:F30", "reason": "x", "printed": { "E30": "Page __ of __" } }""");
        byte[] other = BlankFillerTests.Sheet(more: $"""<row r="30"><c r="E30" t="inlineStr"><is><t>{text}</t></is></c></row>""");

        Action fill = () => BlankFiller.Fill(map, other, One);

        if (accepted)
        {
            fill.Should().NotThrow();
        }
        else
        {
            fill.Should().Throw<WorkbookException>().WithMessage("The blank is not blank.*Form!E30*").Which.Message.Should().NotContain(text);
        }
    }

    [Theory]
    [InlineData("1+1", "D9", "*formula where the official one has none*Form!D9*")]
    [InlineData("1+1", "D8", null)]
    [InlineData("cmd|'/c calc'!A0", "D8", "*starts another program*")]
    [InlineData("[1]Sheet1!A1", "D8", "*reads another file*")]
    [InlineData("_xlfn.WEBSERVICE(\"x\")", "D8", "*reads another file*")]
    [InlineData("hyperlink(\"x\")", "D8", "*reads another file*")]
    [InlineData("\"a|b [c]\"&amp;\"x\"", "D8", null)]
    public void A_formula_in_another_version_stands_where_the_blank_has_one_and_reaches_nothing_outside(string formula, string at, string? message)
    {
        BlankMap map = BlankFillerTests.Map() with { Formulas = [new CellsWithFormulas("Form", "D7:D8")] };
        byte[] other = BlankFillerTests.Sheet(more: $"""<row r="{at[1..]}"><c r="{at}"><f>{formula}</f></c></row>""");

        Action fill = () => BlankFiller.Fill(map, other, One);

        if (message is null)
        {
            fill.Should().NotThrow();
        }
        else
        {
            fill.Should().Throw<WorkbookException>().WithMessage(message).Which.Message.Should().NotContain(formula);
        }
    }

    [Theory]
    [InlineData("""<definedNames><definedName name="A">cmd|'/c calc'!A0</definedName></definedNames>""", null)]
    [InlineData(null, """<dataValidations><dataValidation sqref="A1"><formula1>[1]Sheet!A1</formula1></dataValidation></dataValidations>""")]
    [InlineData(null, """<conditionalFormatting sqref="A1"><cfRule><formula>cmd|'/c calc'!A0</formula></cfRule></conditionalFormatting>""")]
    public void A_formula_that_reaches_outside_is_found_wherever_a_workbook_keeps_formulas(string? inWorkbook, string? inSheet)
    {
        byte[] other = BlankFillerTests.Sheet(change: parts =>
        {
            Put(parts, "xl/workbook.xml", "</workbook>", inWorkbook);
            Put(parts, "xl/worksheets/sheet1.xml", "</worksheet>", inSheet);
        });

        Action fill = () => BlankFiller.Fill(BlankFillerTests.Map(), other, One);

        fill.Should().Throw<WorkbookException>().WithMessage("*starts another program or reads another file*");
    }

    [Theory]
    [InlineData("xl/_rels/workbook.xml.rels", "http://schemas.microsoft.com/office/2006/relationships/vbaProject", "vbaProject.bin", "xl/vbaProject.bin", "")]
    [InlineData("xl/_rels/workbook.xml.rels", Office + "/externalLink", "externalLinks/externalLink1.xml", "xl/externalLinks/externalLink1.xml", "")]
    [InlineData("xl/worksheets/_rels/sheet1.xml.rels", Office + "/oleObject", "../embeddings/oleObject1.bin", "xl/embeddings/oleObject1.bin", "")]
    [InlineData("xl/worksheets/_rels/sheet1.xml.rels", Office + "/control", "../activeX/activeX1.xml", "xl/activeX/activeX1.xml", "")]
    [InlineData("xl/worksheets/_rels/sheet1.xml.rels", Office + "/image", "http://example.invalid/a.png", null, " TargetMode=\"External\"")]
    [InlineData("_rels/.rels", "http://schemas.openxmlformats.org/package/2006/relationships/metadata/thumbnail", "docProps/thumbnail.jpeg", "docProps/thumbnail.jpeg", "")]
    [InlineData(null, null, null, "xl/vbaProject.bin", "")]
    public void A_part_the_official_blank_does_not_have_is_refused_in_another_version(string? links, string? type, string? target, string? part, string mode)
    {
        byte[] other = BlankFillerTests.Sheet(change: parts =>
        {
            Put(parts, links ?? "_rels/.rels", "</Relationships>", links is null ? null : $"""<Relationship Id="rId77" Type="{type}" Target="{target}"{mode}/>""");
            if (part is not null)
            {
                parts[part] = Encoding.UTF8.GetBytes("<x/>");
            }
        });

        Action fill = () => BlankFiller.Fill(BlankFillerTests.Map(), other, One);

        fill.Should().Throw<WorkbookException>().WithMessage("*such as a macro*").Which.Message.Should().NotContainAny("vba", "example", "ole");
    }

    [Theory]
    [InlineData("<externalLink/>", true)]
    [InlineData("<externalLink><ddeLink ddeService=\"cmd\"/></externalLink>", false)]
    [InlineData("<externalLink><oleLink/></externalLink>", false)]
    [InlineData("<externalLink><externalBook><sheetDataSet><v>LEFTOVER</v></sheetDataSet></externalBook></externalLink>", false)]
    public void A_reviewed_link_to_another_file_passes_only_while_it_is_empty(string link, bool accepted)
    {
        BlankMap map = BlankFillerTests.Map() with { Reviewed = [new ReviewedFinding(null, "xl/externalLinks/externalLink1.xml", "empty")] };
        byte[] other = BlankFillerTests.Sheet(change: parts =>
        {
            Put(parts, "xl/_rels/workbook.xml.rels", "</Relationships>", $"""<Relationship Id="rId77" Type="{Office}/externalLink" Target="externalLinks/externalLink1.xml"/>""");
            parts["xl/externalLinks/externalLink1.xml"] = Encoding.UTF8.GetBytes(link);
        });

        Action fill = () => BlankFiller.Fill(map, other, One);

        if (accepted)
        {
            fill.Should().NotThrow();
        }
        else
        {
            fill.Should().Throw<WorkbookException>().WithMessage("*such as a macro*");
        }
    }

    [Theory]
    [InlineData("docProps/core.xml", "core-properties", "package/2006/relationships/metadata/core-properties",
        "title subject creator keywords description lastModifiedBy category contentStatus identifier language version somethingNew")]
    [InlineData("meta/other.xml", "extended-properties", "officeDocument/2006/relationships/extended-properties", "Template Manager Company HyperlinkBase TitlesOfParts HeadingPairs PresentationFormat")]
    [InlineData("docProps/custom.xml", "custom-properties", "officeDocument/2006/relationships/custom-properties", "lpwstr lpstr bstr")]
    public void Every_property_a_person_may_have_typed_is_gone_from_a_copy(string part, string kind, string type, string fields)
    {
        string[] names = fields.Split(' ');
        string held = string.Concat(names.Select(name => kind.StartsWith("custom", StringComparison.Ordinal)
            ? $"""<property name="WHO {name}"><{name}>LEFTOVER {name}</{name}></property>"""
            : $"<{name}>LEFTOVER {name}</{name}>"));
        byte[] blank = BlankFillerTests.Sheet(change: parts =>
        {
            Put(parts, "_rels/.rels", "</Relationships>", $"""<Relationship Id="rId77" Type="http://schemas.openxmlformats.org/{type}" Target="{part}"/>""");
            parts[part] = Encoding.UTF8.GetBytes($"<Properties xmlns=\"urn:{kind}\">{held}<revision>4</revision></Properties>");
        });

        byte[] copy = BlankFiller.Fill(BlankFillerTests.Map() with { Blank = BlankFillerTests.Map().Blank with { Sha256 = Convert.ToHexString(SHA256.HashData(blank)) } }, blank, One).Copies[0];

        Encoding.UTF8.GetString(WorkbookFiles.Parts(blank)[part]).Should().Contain("LEFTOVER " + names[^1]);
        string left = Encoding.UTF8.GetString(WorkbookFiles.Parts(copy)[part]);
        left.Should().Contain("<revision>4</revision>").And.NotContainAny("LEFTOVER", "WHO");
        BlankScan.Read(blank).Count(finding => finding.Kind == FindingKind.PersonalProperty).Should().Be(names.Length);
        BlankScan.Read(copy).Should().NotContain(finding => finding.Kind == FindingKind.PersonalProperty);
    }

    private static void Put(Dictionary<string, byte[]> parts, string part, string before, string? added)
    {
        string text = Encoding.UTF8.GetString(parts[part]);
        text.Should().Contain(before);
        parts[part] = Encoding.UTF8.GetBytes(text.Replace(before, added + before, StringComparison.Ordinal));
    }
}
