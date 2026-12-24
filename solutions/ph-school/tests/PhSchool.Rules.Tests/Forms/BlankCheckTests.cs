using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>What is checked and cleaned in a blank, and how a problem names its place.</summary>
public sealed class BlankCheckTests
{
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
    public void A_map_that_writes_over_something_the_blank_has_is_caught_in_every_row(string left, string at)
    {
        byte[] blank = BlankFillerTests.Sheet(more: left);

        Action fill = () => BlankFiller.Fill(MapOf(blank), blank, BlankFillerTests.Data(years: 0, learners: 0));

        fill.Should().Throw<WorkbookException>().WithMessage($"The blank is not blank.*Form!{at}*").Which.Message.Should().NotContainAny("LEFTOVER", "4321");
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

        byte[] copy = BlankFiller.Fill(MapOf(blank), blank, One).Copies[0];

        Encoding.UTF8.GetString(WorkbookFiles.Parts(blank)[part]).Should().Contain("LEFTOVER " + names[^1]);
        string left = Encoding.UTF8.GetString(WorkbookFiles.Parts(copy)[part]);
        left.Should().Contain("<revision>4</revision>").And.NotContainAny("LEFTOVER", "WHO");
        BlankScan.Read(blank).Count(finding => finding.Kind == FindingKind.PersonalProperty).Should().Be(names.Length);
        BlankScan.Read(copy).Should().NotContain(finding => finding.Kind == FindingKind.PersonalProperty);
    }

    private static BlankMap MapOf(byte[] blank)
    {
        BlankMap map = BlankFillerTests.Map();
        return map with { Blank = map.Blank with { Sha256 = Convert.ToHexString(SHA256.HashData(blank)) } };
    }

    private static void Put(Dictionary<string, byte[]> parts, string part, string before, string? added)
    {
        string text = Encoding.UTF8.GetString(parts[part]);
        text.Should().Contain(before);
        parts[part] = Encoding.UTF8.GetBytes(text.Replace(before, added + before, StringComparison.Ordinal));
    }
}
