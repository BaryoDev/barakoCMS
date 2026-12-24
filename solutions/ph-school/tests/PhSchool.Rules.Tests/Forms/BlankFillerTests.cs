using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>What a map and its filler do, on a made-up blank. OfficialBlankTests does the same on the real ones.</summary>
public sealed class BlankFillerTests
{
    internal static readonly byte[] Blank = Sheet();

    [Fact]
    public void A_value_goes_to_its_cell_and_a_repeated_part_to_each_place()
    {
        FilledBlank filled = BlankFiller.Fill(Map(), Blank, Data(years: 2));

        filled.Problems.Should().BeEmpty();
        filled.IsTheMappedBlank.Should().BeTrue();
        SheetContents sheet = WorkbookContents.Read(filled.Copies.Should().ContainSingle().Subject).Sheets[0];
        sheet["B1"]!.Text.Should().Be("Invented Academy");
        sheet["B3"]!.Number.Should().Be(7);
        sheet["B13"]!.Number.Should().Be(8);
        sheet["C13"]!.Text.Should().Be("Grade 8 of Invented Academy {x}");
    }

    [Fact]
    public void A_place_without_an_item_stays_blank_and_is_no_problem()
    {
        FilledBlank filled = BlankFiller.Fill(Map(), Blank, Data(years: 1));

        filled.Problems.Should().BeEmpty();
        SheetContents sheet = WorkbookContents.Read(filled.Copies[0]).Sheets[0];
        sheet["B3"]!.Number.Should().Be(7);
        sheet["B13"].Should().BeNull();
        sheet["C13"].Should().BeNull();
    }

    [Fact]
    public void More_items_than_places_is_reported()
    {
        FilledBlank filled = BlankFiller.Fill(Map(), Blank, Data(years: 3));

        filled.Problems.Should().ContainSingle().Which.Should().Match<DrawProblem>(problem =>
            problem.Kind == DrawProblemKind.TooManyItems && problem.Path == "years");
    }

    [Fact]
    public void A_list_that_is_missing_or_is_no_list_is_reported()
    {
        FormObject none = Object(("school", Text("Invented Academy")), ("learners", List([])));
        FormObject text = Object(("school", Text("Invented Academy")), ("learners", List([])), ("years", Text("two")));

        BlankFiller.Fill(Map(), Blank, none).Problems.Should().ContainSingle().Which.Kind.Should().Be(DrawProblemKind.MissingPath);
        BlankFiller.Fill(Map(), Blank, text).Problems.Should().ContainSingle().Which.Kind.Should().Be(DrawProblemKind.WrongShape);
    }

    [Fact]
    public void Learners_past_the_last_row_go_on_a_second_copy_with_the_same_heading()
    {
        FilledBlank filled = BlankFiller.Fill(Map(), Blank, Data(years: 0, learners: 3));

        filled.Problems.Should().BeEmpty();
        filled.Copies.Should().HaveCount(2);
        SheetContents first = WorkbookContents.Read(filled.Copies[0]).Sheets[0];
        SheetContents second = WorkbookContents.Read(filled.Copies[1]).Sheets[0];
        first["A21"]!.Text.Should().Be("Learner 2");
        second["A20"]!.Text.Should().Be("Learner 3");
        second["A21"].Should().BeNull();
        second["B1"]!.Text.Should().Be("Invented Academy");
    }

    [Fact]
    public void Another_file_is_filled_only_when_its_printed_text_is_where_the_map_expects_it()
    {
        byte[] respaced = Sheet(a2: "Grade\n  level");
        byte[] moved = Sheet(a1: null, a2: "Grade level");

        BlankFiller.Fill(Map(), respaced, Data(years: 1)).IsTheMappedBlank.Should().BeFalse();
        Action fill = () => BlankFiller.Fill(Map(), moved, Data(years: 1));
        fill.Should().Throw<WorkbookException>().WithMessage("*Form!A1*").And.Message.Should().NotContain("A2");
    }

    [Fact]
    public void A_form_somebody_already_filled_is_refused_without_repeating_what_it_holds()
    {
        byte[] used = BlankFiller.Fill(Map(), Blank, Data(years: 1)).Copies[0];

        Action fill = () => BlankFiller.Fill(Map(), used, Data(years: 1));

        fill.Should().Throw<WorkbookException>().WithMessage("*not blank*Form!B1*").And.Message.Should().NotContain("Invented");
    }

    [Fact]
    public void A_value_too_long_for_its_cell_is_written_whole_and_reported_without_the_value()
    {
        string name = new('W', 31);
        FormObject data = Object(("school", Text(name)), ("years", List([])), ("learners", List([])));

        FilledBlank filled = BlankFiller.Fill(Map(), Blank, data);

        DrawProblem problem = filled.Problems.Should().ContainSingle().Subject;
        problem.Kind.Should().Be(DrawProblemKind.DoesNotFit);
        problem.ToString().Should().NotContain("WW");
        WorkbookContents.Read(filled.Copies[0]).Sheets[0]["B1"]!.Text.Should().Be(name);
    }

    [Theory]
    [InlineData("""{ "sheet": "Form", "range": "A20:A20", "reason": "x" }""", "*both mapped and open*")]
    [InlineData("""{ "sheet": "Form", "range": "C13", "reason": "x" }""", "*both mapped and open*")]
    [InlineData("""{ "sheet": "Back", "range": "C13", "reason": "x" }""", "*without listing it*")]
    [InlineData("""{ "sheet": "Form", "range": "C", "reason": "x" }""", "*not a cell range*")]
    public void A_map_that_contradicts_itself_is_refused(string open, string message)
    {
        Action parse = () => BlankMap.Parse(MapText(open));

        parse.Should().Throw<FormLayoutException>().WithMessage(message);
    }

    [Fact]
    public void A_map_without_anchors_is_refused()
    {
        string json = MapText("");
        int from = json.IndexOf("\"anchors\"", StringComparison.Ordinal);
        int to = json.IndexOf("\"sheets\"", StringComparison.Ordinal);

        Action parse = () => BlankMap.Parse(json[..from] + "\"anchors\": [], " + json[to..]);

        parse.Should().Throw<FormLayoutException>().WithMessage("*no anchor*");
    }

    internal static FormObject Data(int years, int learners = 1) => Object(
        ("school", Text("Invented Academy")),
        ("years", List(Enumerable.Range(0, years).Select(year => (FormData)Object(("grade", Number(7 + year)))))),
        ("learners", List(Enumerable.Range(1, learners).Select(learner => (FormData)Object(("name", Text($"Learner {learner}")))))));

    internal static BlankMap Map(string open = "") => BlankMap.Parse(MapText(open));

    private static string MapText(string open) => $$$"""
        {
          "form": "X1", "title": "Invented form",
          "blank": { "name": "x1.xlsx", "sha256": "{{{Convert.ToHexString(SHA256.HashData(Blank))}}}", "sourcePage": "none" },
          "source": { "instrument": "none", "paragraph": null, "effectiveFrom": null, "status": "Assumption" },
          "drawnFor": "tests",
          "anchors": [ { "sheet": "Form", "at": "A1", "text": "School" }, { "sheet": "Form", "at": "A2", "text": "Grade level" } ],
          "sheets": [ { "name": "Form",
            "cells": [ { "at": "B1", "bind": "school", "fits": 30 } ],
            "blocks": [ { "name": "learners", "list": "learners", "firstRow": 20, "itemsPerPage": 2, "cells": [ { "at": "A20", "bind": "name", "fits": 12 } ] } ] } ],
          "repeats": [ { "list": "years", "places": [ { "item": 0, "sheet": "Form" }, { "item": 1, "sheet": "Form", "rowsDown": 10 } ],
            "cells": [ { "at": "B3", "bind": "grade" }, { "at": "C3", "template": "Grade {grade} of {/school} {{x}}" } ] } ],
          "open": [ {{{open}}} ]
        }
        """;

    internal static byte[] Sheet(string? a1 = "School", string? a2 = "Grade level", string more = "", Action<Dictionary<string, byte[]>>? change = null) => FakeOfficialBlank.Build(parts =>
    {
        string Printed(string at, string? text) => text is null ? "" : $"""<c r="{at}" t="inlineStr"><is><t xml:space="preserve">{text}</t></is></c>""";
        parts["xl/workbook.xml"] = Encoding.UTF8.GetBytes("""
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Form" sheetId="1" r:id="rId1"/></sheets></workbook>
            """);
        parts["xl/sharedStrings.xml"] = Encoding.UTF8.GetBytes("""<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"/>""");
        parts["xl/worksheets/sheet1.xml"] = Encoding.UTF8.GetBytes($"""
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1">{Printed("A1", a1)}<c r="B1" s="2"/></row><row r="2">{Printed("A2", a2)}</row>{more}</sheetData></worksheet>
            """);
        change?.Invoke(parts);
    });
}
