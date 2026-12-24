using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>What a filled copy keeps of the things somebody left in a blank.</summary>
public sealed class LeftoverTests
{
    private const string AllReviewed = """
        { "sheet": "Form", "place": "A6 A4 D5 F5 B1", "reason": "printed" },
        { "sheet": "#2", "place": "A1 A3 B1", "reason": "a list" }, { "sheet": "#2", "place": "B3:C3", "reason": "invented" }, { "sheet": "#2", "place": "rId9", "reason": "invented" }, { "sheet": null, "place": "xl/externalLinks/externalLink1.xml", "reason": "empty" }
        """;

    private static readonly byte[] Blank = LeftoverBlank.Build();

    [Fact]
    public void A_copy_holds_nothing_of_what_was_left_anywhere_in_the_file()
    {
        byte[] blank = LeftoverBlank.Build(parts => parts.Remove("xl/worksheets/_rels/sheet2.xml.rels"));
        const string all = """{ "sheet": "#2", "range": "A2:B3", "reason": "left over" }, { "sheet": "#2", "range": "C3", "reason": "left over" }""";

        byte[] copy = BlankFiller.Fill(Map(blank, all), blank, School("Invented Academy")).Copies.Should().ContainSingle().Subject;

        string[] before = [.. LeftoverBlank.Secrets.Where(secret => IsIn(blank, secret))];
        before.Should().BeEquivalentTo(LeftoverBlank.Secrets, "the test needs each of them to be there first");
        LeftoverBlank.Secrets.Where(secret => IsIn(copy, secret)).Should().Equal(["Nickname"], "only the name of the hidden sheet is kept");
        IsIn(copy, "Write the full name").Should().BeTrue();
        IsIn(copy, "Invented Academy").Should().BeTrue();
    }

    [Fact]
    public void Clearing_keeps_the_style_the_formulas_and_a_text_that_is_printed_elsewhere()
    {
        byte[] copy = BlankFiller.Fill(Map(Blank, """{ "sheet": "#2", "range": "A2:B3", "reason": "left over" }"""), Blank, School("X")).Copies[0];

        WorkbookContents contents = WorkbookContents.Read(copy);
        contents.Sheets[0]["B2"]!.Text.Should().Be("Male");
        contents.Sheets[1]["A3"].Should().BeNull();
        contents.Sheets[1]["B1"]!.Number.Should().Be(5);
        contents.Sheets[1]["C2"]!.Formula.Should().Be("B2*2+123");
        contents.Sheets[1]["C2"]!.Number.Should().BeNull();
    }

    [Fact]
    public void No_copy_is_made_when_a_formula_would_fill_a_cleared_cell_again()
    {
        Action fill = () => BlankFiller.Fill(Map(Blank, """{ "sheet": "#2", "range": "B2:C2", "reason": "left over" }"""), Blank, School("X"));

        fill.Should().Throw<WorkbookException>().WithMessage("*#2!B2:C2*no copy is made*");
    }

    [Theory]
    [InlineData("</sheetData>", """<row r="8"><c r="H8"><v>4321</v></c></row></sheetData>""", "#2!H8")]
    [InlineData("<v>5</v></c>", """<v>5</v></c><c r="C1"><v>4321</v></c>""", "#2!B1:C1")]
    public void Another_version_is_filled_only_when_everything_in_it_was_looked_at(string at, string added, string place)
    {
        const string clear = """{ "sheet": "#2", "range": "A2:B2", "reason": "left over" }""";
        BlankMap map = Map([1, 2, 3], clear, AllReviewed);

        BlankFiller.Fill(map, Blank, School("X")).IsTheMappedBlank.Should().BeFalse();

        byte[] withMore = LeftoverBlank.Build(parts => parts["xl/worksheets/sheet2.xml"] = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(parts["xl/worksheets/sheet2.xml"]).Replace(at, added)));
        Action fill = () => BlankFiller.Fill(map, withMore, School("X"));
        string said = fill.Should().Throw<WorkbookException>().WithMessage($"*nobody has looked at*{place}*").Which.Message;
        said.Should().NotContain("4321").And.NotContain("A2").And.NotContain("Nickname");
    }

    [Fact]
    public void A_hidden_sheet_is_not_reachable_by_number_once_it_is_visible()
    {
        byte[] shown = LeftoverBlank.Build(parts => parts["xl/workbook.xml"] = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(parts["xl/workbook.xml"]).Replace(" state=\"veryHidden\"", "")));

        FillOptions options = new() { Clear = [new CellsToClear("#2", CellRange.Parse("A2:B2"))] };
        Action fill = () => TemplateFiller.Fill(shown, [], options);

        fill.Should().Throw<WorkbookException>().WithMessage("*no sheet '#2'*");
    }

    [Theory]
    [InlineData("3", "7", "Page 3 of 7")]
    [InlineData("3", null, "Page 3 of ________")]
    [InlineData(null, null, "Page __ of ____")]
    public void Printed_words_with_gaps_keep_the_words_and_the_gaps_without_a_value(string? page, string? pages, string expected)
    {
        FormObject data = Object(("school", Text("X")), ("page", Or(page)), ("pages", Or(pages)));

        FilledBlank filled = BlankFiller.Fill(Map(Blank, "", "", PageCell("Page {page} of {pages}")), Blank, data);

        filled.Problems.Should().BeEmpty();
        WorkbookContents.Read(filled.Copies[0]).Sheets[0]["A2"]!.Text.Should().Be(expected);
    }

    [Fact]
    public void A_cell_with_other_printed_words_than_the_map_says_is_refused()
    {
        BlankMap map = Map(Blank, "", "", PageCell("Sheet {page} of {pages}", "Sheet __ of __"));

        Action fill = () => BlankFiller.Fill(map, Blank, Object(("school", Text("X")), ("page", Text("1")), ("pages", Text("2"))));

        fill.Should().Throw<WorkbookException>().WithMessage("*not blank*Form!A2*");
    }

    [Theory]
    [InlineData("""{ "sheet": "Form", "range": "A1:B1", "reason": "x" }""", "", "", "*B1 is both mapped and cleared*")]
    [InlineData("""{ "sheet": "Form", "range": "A", "reason": "x" }""", "", "", "*not a cell range*")]
    [InlineData("""{ "sheet": "Form", "range": "A5", "reason": "" }""", "", "", "*cleared without a reason*")]
    [InlineData("", """{ "sheet": "Form", "place": "A5", "reason": "" }""", "", "*reviewed without a reason*")]
    [InlineData("", "", ", { \"at\": \"A2\", \"template\": \"Sheet {page}\", \"printed\": \"Page __\" }", "*A2 does not keep the printed words*")]
    [InlineData("", "", ", { \"at\": \"A2\", \"bind\": \"page\", \"printed\": \"Page __\" }", "*A2 does not keep the printed words*")]
    public void A_map_that_hides_what_it_does_is_refused(string clear, string reviewed, string cell, string message)
    {
        Action parse = () => Map(Blank, clear, reviewed, cell);

        parse.Should().Throw<FormLayoutException>().WithMessage(message);
    }

    private static bool IsIn(byte[] file, string text) =>
        WorkbookFiles.Parts(file).Values.Any(part => Encoding.UTF8.GetString(part).Contains(text, StringComparison.Ordinal));

    private static FormObject School(string name) => Object(("school", Text(name)));

    private static FormData Or(string? text) => text is null ? FormData.Blank : Text(text);

    private static string PageCell(string template, string printed = "Page ___ of _______") =>
        $$""", { "at": "A2", "template": "{{template}}", "printed": "{{printed}}" }""";

    private static BlankMap Map(byte[] blank, string clear, string reviewed = "", string cell = "", string formulas = "Form B6|#2 C2") => BlankMap.Parse($$"""
        {
          "form": "X2", "title": "Invented form",
          "blank": { "name": "x2.xlsx", "sha256": "{{Convert.ToHexString(SHA256.HashData(blank))}}", "sourcePage": "none" },
          "source": { "instrument": "none", "paragraph": null, "effectiveFrom": null, "status": "Assumption" },
          "drawnFor": "tests",
          "anchors": [ { "sheet": "Form", "at": "A1", "text": "School" } ],
          "sheets": [ { "name": "Form", "cells": [ { "at": "B1", "bind": "school" }{{cell}} ] } ],
          "clear": [ {{clear}} ],
          "formulas": [ {{string.Join(", ", formulas.Split('|').Select(cells => cells.Split(' ')).Select(cells => $$"""{ "sheet": "{{cells[0]}}", "ranges": "{{cells[1]}}" }"""))}} ],
          "reviewed": [ {{reviewed}} ]
        }
        """);
}
