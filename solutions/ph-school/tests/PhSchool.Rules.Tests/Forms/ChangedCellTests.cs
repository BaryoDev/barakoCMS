using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>Where a filled copy is allowed to differ from its blank in more than an empty cell.</summary>
public sealed class ChangedCellTests
{
    private const string Names = """{ "sheet": "Form", "range": "B5:C6", "reason": "a name does not fit" }""";

    [Fact]
    public void Each_row_of_a_listed_range_becomes_one_cell_and_the_user_is_told()
    {
        byte[] blank = Sheet();

        FilledBlank filled = BlankFiller.Fill(Map(blank, Names), blank, Learners(2));

        filled.Problems.Should().BeEmpty();
        filled.Changed.Should().ContainSingle().Which.ToString().Should().Be("Form!B5:C6");
        WorkbookComparer.Compare(blank, filled.Copies[0]).Where(difference => difference.Kind == WorkbookDifferenceKind.Merge)
            .Select(difference => difference.At).Should().Equal("B5:C5", "B6:C6");
        Xml(filled.Copies[0]).Should().Contain("""</sheetData><mergeCells count="2"><mergeCell ref="B5:C5"/><mergeCell ref="B6:C6"/></mergeCells><pageMargins""".Replace("/>", " />"));
    }

    [Fact]
    public void Rows_the_blank_has_as_one_cell_already_are_no_change()
    {
        byte[] blank = Sheet(merges: """<mergeCells count="2"><mergeCell ref="B5:C5"/><mergeCell ref="B6:C6"/></mergeCells>""");

        FilledBlank filled = BlankFiller.Fill(Map(blank, Names), blank, Learners(2));

        filled.Changed.Should().BeEmpty();
        WorkbookContents.Read(filled.Copies[0]).Sheets[0]["B6"]!.Text.Should().Be("Learner 2");
    }

    [Theory]
    [InlineData("""<c r="C6"><v>7</v></c>""", "")]
    [InlineData("""<c r="C6"><f>A5</f></c>""", "")]
    [InlineData("", """<mergeCells count="1"><mergeCell ref="C6:D6"/></mergeCells>""")]
    public void A_merge_that_would_hide_something_is_refused(string beside, string merges)
    {
        byte[] blank = Sheet(beside, merges);

        Action fill = () => BlankFiller.Fill(Map(blank, Names), blank, Learners(1));

        fill.Should().Throw<WorkbookException>().WithMessage("*Form!B6:C6 cannot be made one cell*");
    }

    [Theory]
    [InlineData("""{ "sheet": "Form", "range": "B5:B6", "reason": "x" }""", "*no cells to make one of*")]
    [InlineData("""{ "sheet": "Form", "range": "B5:C6", "reason": "" }""", "*merged without a reason*")]
    [InlineData("""{ "sheet": "Back", "range": "B5:C6", "reason": "x" }""", "*without listing it*")]
    [InlineData("""{ "sheet": "Form", "range": "A5:B6", "reason": "x" }""", "*B5 is both mapped and hidden by a merged cell*")]
    public void A_map_with_a_merge_that_makes_no_sense_is_refused(string merge, string message)
    {
        Action parse = () => Map(Sheet(), merge);

        parse.Should().Throw<FormLayoutException>().WithMessage(message);
    }

    [Fact]
    public void A_value_written_shorter_than_the_form_asks_for_is_told_only_where_there_is_one()
    {
        const string rows = """{ "sheet": "Form", "range": "B5:B5", "reason": "the first" }, { "sheet": "Form", "range": "B6:B6", "reason": "the second" }""";
        byte[] blank = Sheet();

        FilledBlank filled = BlankFiller.Fill(Map(blank, shorten: rows), blank, Learners(1));

        filled.Changed.Should().Equal(new ChangedCells("Form", "B5:B5", "the first"));
        BlankFiller.Fill(Map(blank, shorten: rows), blank, Learners(2)).Changed.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("""{ "sheet": "Form", "range": "B", "reason": "x" }""", "*'B' is not a cell range*")]
    [InlineData("""{ "sheet": "Form", "range": "B5", "reason": "" }""", "*B5 is shortened without a reason*")]
    [InlineData("""{ "sheet": "Back", "range": "B5", "reason": "x" }""", "*without listing it*")]
    public void A_map_with_a_shorter_value_that_makes_no_sense_is_refused(string shorten, string message)
    {
        Action parse = () => Map(Sheet(), shorten: shorten);

        parse.Should().Throw<FormLayoutException>().WithMessage(message);
    }

    [Fact]
    public void A_value_takes_the_place_of_the_printed_word_and_row_number_only_where_there_is_one()
    {
        byte[] blank = Sheet();

        SheetContents sheet = WorkbookContents.Read(BlankFiller.Fill(Map(blank), blank, Learners(1)).Copies[0]).Sheets[0];

        sheet["A5"]!.Text.Should().Be("999900000001");
        sheet["A6"]!.Number.Should().Be(2, "the second row has no learner");
        sheet["D1"]!.Text.Should().Be("GURO A. HALIMBAWA");
        SheetContents unnamed = WorkbookContents.Read(BlankFiller.Fill(Map(blank), blank, Object(("teacher", FormData.Blank), ("learners", List([])))).Copies[0]).Sheets[0];
        unnamed["D1"]!.Text.Should().Be("NAME");
        unnamed["A5"]!.Number.Should().Be(1);
    }

    [Theory]
    [InlineData("""<c r="A5"><v>1</v></c>""", """<c r="A5"><v>999900000009</v></c>""", "A5")]
    [InlineData("""<c r="A5"><v>1</v></c>""", """<c r="A5"><v>2</v></c>""", "A5")]
    [InlineData("<t>NAME</t>", "<t>GURO B. HALIMBAWA</t>", "D1")]
    public void Anything_else_than_the_expected_print_there_is_a_form_somebody_filled(string printed, string found, string at)
    {
        byte[] blank = Sheet(change: xml => xml.Replace(printed, found));

        Action fill = () => BlankFiller.Fill(Map(blank), blank, Learners(1));

        fill.Should().Throw<WorkbookException>().WithMessage($"*not blank*Form!{at}*").And.Message.Should().NotContain("9999").And.NotContain("GURO");
    }

    [Fact]
    public void More_subjects_than_a_person_has_rows_for_is_reported()
    {
        byte[] blank = Sheet();
        FormObject data = Object(("teacher", Text("GURO")), ("learners", List([Object(
            ("lrn", Text("999900000001")), ("name", Text("Learner 1")), ("subjects", List([Text("One"), Text("Two")])))])));

        FilledBlank filled = BlankFiller.Fill(Map(blank), blank, data);

        filled.Problems.Should().ContainSingle().Which.Should().Match<DrawProblem>(problem =>
            problem.Kind == DrawProblemKind.TooManyItems && problem.Path == "learners.*.subjects" && problem.At == "E5");
    }

    [Fact]
    public void A_cleared_cell_loses_its_link_and_the_address_behind_it()
    {
        static byte[] With(Dictionary<string, byte[]> parts, string part, string at, string more) =>
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(parts[part]).Replace(at, more));
        byte[] blank = LeftoverBlank.Build(parts =>
        {
            parts["xl/worksheets/sheet2.xml"] = With(parts, "xl/worksheets/sheet2.xml", "</sheetData>",
                """</sheetData><hyperlinks xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><hyperlink ref="C3" r:id="rId9"/><hyperlink ref="A1" r:id="rId8"/></hyperlinks>""");
            parts["xl/worksheets/_rels/sheet2.xml.rels"] = With(parts, "xl/worksheets/_rels/sheet2.xml.rels", "</Relationships>",
                """<Relationship Id="rId8" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink" Target="https://halimbawa.invalid/" TargetMode="External"/></Relationships>""");
        });

        byte[] copy = TemplateFiller.Fill(blank, [], new FillOptions { Clear = [new CellsToClear("#2", CellRange.Parse("C3"))] }).File;

        Dictionary<string, byte[]> parts = WorkbookFiles.Parts(copy);
        parts.Values.Select(Encoding.UTF8.GetString).Should().NotContain(part => part.Contains("sample@halimbawa"));
        Encoding.UTF8.GetString(parts["xl/worksheets/_rels/sheet2.xml.rels"]).Should().Contain("https://halimbawa.invalid/");
        Encoding.UTF8.GetString(parts["xl/worksheets/sheet2.xml"]).Should().Contain("ref=\"A1\"").And.NotContain("ref=\"C3\"");
    }

    private static FormObject Learners(int count) => Object(
        ("teacher", Text("GURO A. HALIMBAWA")),
        ("learners", List(Enumerable.Range(1, count).Select(i => (FormData)Object(
            ("lrn", Text($"9999{i:00000000}")), ("name", Text($"Learner {i}")), ("subjects", List([Text("One")])))))));

    private static string Xml(byte[] file) => Encoding.UTF8.GetString(WorkbookFiles.Parts(file)["xl/worksheets/sheet1.xml"]);

    private static BlankMap Map(byte[] blank, string merge = "", string shorten = "") => BlankMap.Parse($$"""
        {
          "form": "X3", "title": "Invented form",
          "blank": { "name": "x3.xlsx", "sha256": "{{Convert.ToHexString(SHA256.HashData(blank))}}", "sourcePage": "none" },
          "source": { "instrument": "none", "paragraph": null, "effectiveFrom": null, "status": "Assumption" },
          "drawnFor": "tests",
          "anchors": [ { "sheet": "Form", "at": "A1", "text": "School" } ],
          "sheets": [ { "name": "Form",
            "cells": [ { "at": "D1", "bind": "teacher", "replaces": "NAME" } ],
            "blocks": [ { "name": "learners", "list": "learners", "firstRow": 5, "itemsPerPage": 2, "cells": [
              { "at": "A5", "bind": "lrn", "replaces": "#index" }, { "at": "B5", "bind": "name" }, { "at": "E5", "bind": "subjects.0" } ] } ] } ],
          "merge": [ {{merge}} ],
          "shorten": [ {{shorten}} ]
        }
        """);

    private static byte[] Sheet(string beside = "", string merges = "", Func<string, string>? change = null) => FakeOfficialBlank.Build(parts =>
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        parts["xl/workbook.xml"] = Encoding.UTF8.GetBytes(
            $"""<workbook xmlns="{main}" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Form" sheetId="1" r:id="rId1"/></sheets></workbook>""");
        parts["xl/sharedStrings.xml"] = Encoding.UTF8.GetBytes($"""<sst xmlns="{main}"/>""");
        string xml = $"""
            <worksheet xmlns="{main}"><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>School</t></is></c><c r="D1" t="inlineStr"><is><t>NAME</t></is></c></row><row r="5"><c r="A5"><v>1</v></c><c r="C5" s="2"/></row><row r="6"><c r="A6"><v>2</v></c>{beside}</row></sheetData>{merges}<pageMargins left="0.25" right="0.25" top="0.5" bottom="0.5" header="0.3" footer="0.3"/></worksheet>
            """;
        parts["xl/worksheets/sheet1.xml"] = Encoding.UTF8.GetBytes(change?.Invoke(xml) ?? xml);
    });
}
