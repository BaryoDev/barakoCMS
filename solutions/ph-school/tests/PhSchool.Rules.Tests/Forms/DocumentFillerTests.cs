using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Documents;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>What the filler of Word forms does, on an invented one. OfficialDocumentTests does the same on the real one.</summary>
public sealed class DocumentFillerTests
{
    private static readonly byte[] Blank = File("");

    [Fact]
    public void Values_are_written_where_the_map_says_and_nobody_is_named_in_the_properties()
    {
        FilledDocument filled = DocumentFiller.Fill(Map(), Blank, Data());

        filled.Problems.Should().BeEmpty();
        Said(filled.File).Should().Be("Name/ANA|ID (LRN)/7Date|\u00A01|\u00A02|/|\u00A03|\u25A0 Yes \u25A1 No||");
        Encoding.UTF8.GetString(WorkbookFiles.Parts(filled.File)["docProps/custom.xml"]).Should().NotContainAny("AUTHOR", "Creator");
    }

    [Theory]
    [InlineData("123/4")]
    [InlineData("1234")]
    [InlineData("12/34")]
    [InlineData("12")]
    public void A_value_that_does_not_go_in_its_boxes_is_left_out_whole_and_reported(string code)
    {
        FilledDocument filled = DocumentFiller.Fill(Map(), Blank, Data(code: code));

        filled.Problems.Should().ContainSingle().Which.Should().Be(new DrawProblem(DrawProblemKind.NoPlace, "X4", "paragraph 2", "code"));
        Said(filled.File).Should().Contain("|||/||");
    }

    [Theory]
    [InlineData("Maybe")]
    [InlineData("yes")]
    public void An_answer_with_no_box_ticks_nothing_and_is_reported(string answer)
    {
        FilledDocument filled = DocumentFiller.Fill(Map(), Blank, Data(answer: Text(answer)));

        filled.Problems.Should().ContainSingle().Which.Kind.Should().Be(DrawProblemKind.NoPlace);
        Said(filled.File).Should().Contain("\u25A1 Yes \u25A1 No");
    }

    [Theory]
    [InlineData("No", "Yes")]
    [InlineData("Yes", "No")]
    public void Several_answers_tick_their_own_boxes_in_any_order(string first, string second)
    {
        FilledDocument filled = DocumentFiller.Fill(Map(), Blank, Data(answer: List([Text(first), Text(second)])));

        filled.Problems.Should().BeEmpty();
        Said(filled.File).Should().Contain("\u25A0 Yes \u25A0 No");
    }

    [Fact]
    public void Missing_and_blank_values_leave_the_print_alone_and_only_the_missing_are_reported()
    {
        FilledDocument filled = DocumentFiller.Fill(Map(), Blank, Object(("name", FormData.Blank), ("answer", FormData.Blank), ("code", FormData.Blank)));

        filled.Problems.Should().ContainSingle().Which.Should().Be(new DrawProblem(DrawProblemKind.MissingPath, "X4", "paragraph 1", "id"));
        Said(filled.File).Should().Be(Said(Blank));
    }

    [Fact]
    public void A_value_longer_than_its_line_is_written_and_reported()
    {
        FilledDocument filled = DocumentFiller.Fill(Map(), Blank, Data(name: "Maria Subok"));

        filled.Problems.Should().ContainSingle().Which.Kind.Should().Be(DrawProblemKind.DoesNotFit);
        Said(filled.File).Should().StartWith("Name/MARIA SUBOK|");
    }

    [Theory]
    [InlineData("", "", true)]
    [InlineData("<w:p><w:r><w:t>Left by EDITOR</w:t></w:r></w:p>", "*prints something else*", false)]
    [InlineData("<w:p><w:r><w:rPr><w:vanish/></w:rPr></w:r></w:p>", "*prints something else*", false)]
    [InlineData("<w:sectPr><w:vanish/></w:sectPr>", "*nobody has looked at*", false)]
    public void Another_version_is_filled_only_when_it_prints_the_same_and_hides_nothing(string added, string message, bool accepted)
    {
        byte[] other = File(added, resaved: true);

        Func<FilledDocument> fill = () => DocumentFiller.Fill(Map(), other, Data());

        if (accepted)
        {
            fill().IsTheMappedBlank.Should().BeFalse();
        }
        else
        {
            fill.Should().Throw<WorkbookException>().WithMessage(message).And.Message.Should().NotContain("EDITOR");
        }
    }

    [Fact]
    public void A_version_with_comments_in_it_is_refused()
    {
        Dictionary<string, byte[]> parts = WorkbookFiles.Parts(Blank);
        parts["word/comments.xml"] = Encoding.UTF8.GetBytes("<comments/>");

        Action fill = () => DocumentFiller.Fill(Map(), WorkbookFiles.Zip(parts), Data());

        fill.Should().Throw<WorkbookException>().WithMessage("*comments*nobody has looked at*");
    }

    [Theory]
    [InlineData("<w:t>Name</w:t>", "<w:t>Nickname</w:t>", "*printed text differs at paragraph 0*")]
    [InlineData("<w:p/><w:p/><w:p><w:r><w:t>/</w:t></w:r></w:p>", "<w:p><w:r><w:t>9</w:t></w:r></w:p><w:p/><w:p><w:r><w:t>/</w:t></w:r></w:p>", "*not blank*paragraph 2*")]
    public void A_form_that_prints_or_holds_something_else_at_a_field_is_refused(string printed, string found, string message)
    {
        byte[] other = File("", change: xml => xml.Replace(printed, found));
        other.Should().NotEqual(Blank);

        Action fill = () => DocumentFiller.Fill(Map(), other, Data());

        fill.Should().Throw<WorkbookException>().WithMessage(message);
    }

    [Theory]
    [InlineData("\"is\": \"Yes\", ", "", "*does not say for which value*")]
    [InlineData("\"nth\": 2", "\"nth\": 1", "*mapped twice*")]
    [InlineData("\"count\": 4, ", "", "*not complete*")]
    [InlineData("\"reason\": \"signed\"", "\"reason\": \"\"", "*open without a reason*")]
    [InlineData("\"form\"", "\"formula\"", "*formula*")]
    public void A_map_with_a_mistake_is_refused(string good, string bad, string message)
    {
        Action parse = () => DocumentMap.Parse(MapText().Replace(good, bad));

        MapText().Should().Contain(good);
        parse.Should().Throw<FormLayoutException>().WithMessage(message);
    }

    private static FormObject Data(string name = "Ana", string code = "12/3", FormData? answer = null) =>
        Object(("name", Text(name)), ("id", Number(7)), ("code", Text(code)), ("answer", answer ?? Text("Yes")));

    private static DocumentMap Map() => DocumentMap.Parse(MapText());

    private static string MapText() => $$"""
        {
          "form": "X4", "title": "Invented form", "capitals": true,
          "blank": { "name": "x4.docx", "sha256": "{{Convert.ToHexString(SHA256.HashData(Blank))}}", "sourcePage": "none" },
          "source": { "instrument": "none", "paragraph": null, "effectiveFrom": null, "status": "Assumption" },
          "drawnFor": "tests",
          "printedSha256": "{{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("Name\nID (LRN) Date\n\n\n/\n\n\u25A1 Yes \u25A1 No\n")))}}",
          "fields": [
            { "kind": "Under", "at": 0, "label": "Name", "bind": "name", "fits": 5 },
            { "kind": "After", "at": 1, "label": "ID (LRN) Date", "after": "(LRN)", "bind": "id" },
            { "kind": "Boxes", "at": 2, "count": 4, "bind": "code" },
            { "kind": "Tick", "at": 6, "label": "\u25A1 Yes \u25A1 No", "bind": "answer", "is": "Yes", "nth": 1 },
            { "kind": "Tick", "at": 6, "label": "\u25A1 Yes \u25A1 No", "bind": "answer", "is": "No", "nth": 2 }
          ],
          "open": [ { "part": "Signature", "reason": "signed" } ]
        }
        """;

    /// <summary>The text of each paragraph, with a slash between the pieces a value may be put between.</summary>
    private static string Said(byte[] file)
    {
        string xml = Encoding.UTF8.GetString(WorkbookFiles.Parts(file)["word/document.xml"]);
        return Regex.Replace(Regex.Replace(Regex.Replace(xml, "</w:p>|<w:p ?/>", "|"), "<w:br ?/>|<w:t xml:space=\"preserve\"> (?=7)", "/"), "<[^>]*>", "");
    }

    private static byte[] File(string added, bool resaved = false, Func<string, string>? change = null)
    {
        string xml = $"""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Name</w:t></w:r></w:p><w:p><w:r><w:t>ID</w:t><w:tab/></w:r><w:r><w:t xml:space="preserve"> (LRN)</w:t><w:tab/><w:t>Date</w:t></w:r></w:p><w:p/><w:p/><w:p><w:r><w:t>/</w:t></w:r></w:p><w:p/><w:p><w:r><w:t xml:space="preserve">□ Yes </w:t></w:r><w:r><w:t>□ No</w:t></w:r></w:p><w:p/>{added}</w:body></w:document>""";
        return WorkbookFiles.Zip(new Dictionary<string, byte[]>
        {
            ["[Content_Types].xml"] = Encoding.UTF8.GetBytes("""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>"""),
            ["_rels/.rels"] = Encoding.UTF8.GetBytes("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/custom-properties" Target="docProps/custom.xml"/></Relationships>"""),
            ["word/document.xml"] = Encoding.UTF8.GetBytes((change?.Invoke(xml) ?? xml) + (resaved ? "\n" : "")),
            ["docProps/custom.xml"] = Encoding.UTF8.GetBytes(
                """<Properties xmlns:vt="urn:vt"><property name="Creator"><vt:lpwstr>AUTHOR</vt:lpwstr></property><property name="Created"><vt:filetime>2020-01-01T00:00:00Z</vt:filetime></property></Properties>"""),
        });
    }
}
