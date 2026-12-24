using System.Xml.Linq;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

public class TemplateFillerTests
{
    private const string Sheet1 = "xl/worksheets/sheet1.xml";
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private static CellFill Put(string at, string text, string sheet = "Form 1") => CellFill.At(sheet, at, CellContent.Text(text));

    private static XElement SheetOf(byte[] file, string part = Sheet1) =>
        XDocument.Parse(WorkbookFiles.PartText(file, part), LoadOptions.PreserveWhitespace).Root!;

    private static XElement? CellOf(byte[] file, string at, string part = Sheet1) =>
        SheetOf(file, part).Descendants(Main + "c").SingleOrDefault(cell => (string?)cell.Attribute("r") == at);

    [Fact]
    public void Filling_leaves_every_other_part_byte_for_byte()
    {
        byte[] blank = FakeOfficialBlank.Build();

        byte[] filled = TemplateFiller.Fill(blank, [Put("B3", "Paaralang Kathang-isip"), CellFill.At("Form 1", "A5", CellContent.Number(7))]).File;

        Dictionary<string, byte[]> before = WorkbookFiles.Parts(blank);
        Dictionary<string, byte[]> after = WorkbookFiles.Parts(filled);
        after.Keys.Should().Equal(before.Keys);
        before.Should().HaveCount(14);
        string[] changed = [.. before.Keys.Where(part => !before[part].AsSpan().SequenceEqual(after[part]))];
        changed.Should().BeEquivalentTo([Sheet1, "xl/workbook.xml"]);
    }

    [Fact]
    public void Filling_changes_nothing_in_the_sheet_but_the_cells_it_was_given()
    {
        byte[] blank = FakeOfficialBlank.Build();
        byte[] filled = TemplateFiller.Fill(blank, [Put("B3", "Paaralang Kathang-isip"), CellFill.At("Form 1", "A5", CellContent.Number(7))], new FillOptions { ClearFormulaResults = false }).File;
        XElement before = SheetOf(blank);
        XElement after = SheetOf(filled);
        XNode.DeepEquals(before, after).Should().BeFalse();

        foreach (XElement sheet in new[] { before, after })
        {
            foreach (XElement cell in sheet.Descendants(Main + "c").Where(cell => (string?)cell.Attribute("r") is "B3" or "A5"))
            {
                cell.RemoveNodes();
                cell.SetAttributeValue("t", null);
            }
        }

        XNode.DeepEquals(before, after).Should().BeTrue();
        CellOf(filled, "B3")!.Attribute("s")!.Value.Should().Be("2");
    }

    [Fact]
    public void A_filled_value_is_text_whatever_it_looks_like()
    {
        byte[] filled = TemplateFiller.Fill(FakeOfficialBlank.Build(), [Put("B3", "=1+1"), Put("A5", "009999000001")]).File;

        SheetContents sheet = WorkbookContents.Read(filled).Sheets[0];
        sheet["B3"].Should().Be(new CellValue("=1+1", null, null));
        sheet["A5"].Should().Be(new CellValue("009999000001", null, null));
        CellOf(filled, "B3")!.Element(Main + "f").Should().BeNull();
    }

    [Fact]
    public void A_name_finds_its_cell_and_the_first_cell_of_a_merged_range()
    {
        byte[] filled = TemplateFiller.Fill(
            FakeOfficialBlank.Build(),
            [
                CellFill.Named("schoolname", CellContent.Text("By name")),
                CellFill.Named("Adviser", CellContent.Text("Front"), "Form 1"),
                CellFill.Named("Adviser", CellContent.Text("Back"), "Back"),
            ]).File;

        WorkbookContents contents = WorkbookContents.Read(filled);
        contents.Sheets[0]["B3"]!.Text.Should().Be("By name");
        contents.Sheets[0]["F3"]!.Text.Should().Be("Front");
        contents.Sheets[1]["B1"]!.Text.Should().Be("Back");
        contents.Sheets[1]["A1"]!.Number.Should().Be(1);
    }

    [Theory]
    [InlineData("Adviser", "Several sheets")]
    [InlineData("Nobody", "no name 'Nobody'")]
    [InlineData("Block", "more than one cell")]
    [InlineData("Rate", "does not stand for a cell")]
    public void A_name_that_is_not_one_cell_is_refused(string name, string problem)
    {
        Action fill = () => TemplateFiller.Fill(FakeOfficialBlank.Build(), [CellFill.Named(name, CellContent.Text("x"))]);

        fill.Should().Throw<WorkbookException>().Which.Message.Should().Contain(problem);
    }

    [Fact]
    public void A_cell_the_blank_does_not_have_is_added_in_order_with_the_style_of_its_row_or_column()
    {
        byte[] filled = TemplateFiller.Fill(
            FakeOfficialBlank.Build(), [Put("B5", "row style"), Put("B7", "column style"), Put("G12", "past the end")]).File;

        XElement data = SheetOf(filled).Element(Main + "sheetData")!;
        data.Elements(Main + "row").Select(row => (string?)row.Attribute("r")).Should().Equal("1", "3", "5", "6", "7", "9", "12");
        data.Elements(Main + "row").ElementAt(2).Elements(Main + "c").Select(cell => (string?)cell.Attribute("r"))
            .Should().Equal("A5", "B5", "C5", "E5");
        CellOf(filled, "B5")!.Attribute("s")!.Value.Should().Be("3");
        CellOf(filled, "B7")!.Attribute("s")!.Value.Should().Be("2");
        CellOf(filled, "G12")!.Attribute("s").Should().BeNull();
        SheetOf(filled).Element(Main + "dimension")!.Attribute("ref")!.Value.Should().Be("A1:G12");
    }

    [Fact]
    public void Cells_and_rows_without_addresses_stay_where_they_were()
    {
        byte[] filled = TemplateFiller.Fill(
            FakeOfficialBlank.Build(), [Put("C1", "new", "Back"), Put("B3", "also new", "Back"), Put("A2", "between", "Back")]).File;

        SheetContents back = WorkbookContents.Read(filled).Sheets[1];
        back.Cells.OrderBy(cell => cell.Key).Select(cell => $"{cell.Key} {cell.Value}")
            .Should().Equal("A1 1", "B1 2", "C1 new", "A2 between", "A3 Remarks", "B3 also new");
    }

    [Fact]
    public void Blank_content_clears_a_cell_and_keeps_its_style()
    {
        byte[] filled = TemplateFiller.Fill(FakeOfficialBlank.Build(), [CellFill.At("Form 1", "A1", CellContent.Empty)]).File;

        WorkbookContents.Read(filled).Sheets[0]["A1"].Should().BeNull();
        CellOf(filled, "A1")!.Attribute("s")!.Value.Should().Be("1");
    }

    [Theory]
    [InlineData("C9")]
    [InlineData("E6")]
    [InlineData("E5")]
    [InlineData("D9")]
    [InlineData("E9")]
    public void A_cell_that_holds_a_formula_is_not_overwritten(string at)
    {
        Action fill = () => TemplateFiller.Fill(FakeOfficialBlank.Build(), [Put(at, "x")]);

        fill.Should().Throw<WorkbookException>().Which.Message.Should().Contain($"Form 1!{at} holds a formula");
    }

    [Fact]
    public void A_formula_can_be_kept_and_is_reported()
    {
        byte[] blank = FakeOfficialBlank.Build();

        FilledTemplate filled = TemplateFiller.Fill(blank, [Put("C9", "x"), Put("B3", "y")], new FillOptions { Formulas = FormulaCells.Keep });

        filled.FormulasMet.Should().Equal("Form 1!C9");
        WorkbookContents.Read(filled.File).Sheets[0]["C9"]!.Formula.Should().Be("SUM(C5:C6)");
        WorkbookContents.Read(filled.File).Sheets[0]["B3"]!.Text.Should().Be("y");
        WorkbookFiles.Parts(filled.File).Should().ContainKey("xl/calcChain.xml");
    }

    [Fact]
    public void Replacing_a_formula_takes_the_calculation_chain_out_everywhere_it_is_mentioned()
    {
        FilledTemplate filled = TemplateFiller.Fill(
            FakeOfficialBlank.Build(), [CellFill.At("Form 1", "C9", CellContent.Number(3))], new FillOptions { Formulas = FormulaCells.Replace });

        filled.FormulasMet.Should().Equal("Form 1!C9");
        WorkbookContents.Read(filled.File).Sheets[0]["C9"].Should().Be(new CellValue(null, 3, null));
        Dictionary<string, byte[]> parts = WorkbookFiles.Parts(filled.File);
        parts.Should().HaveCount(13).And.NotContainKey("xl/calcChain.xml");
        WorkbookFiles.PartText(filled.File, "[Content_Types].xml").Should().NotContain("calcChain").And.Contain("/xl/styles.xml");
        WorkbookFiles.PartText(filled.File, "xl/_rels/workbook.xml.rels").Should().NotContain("calcChain").And.Contain("rId4");
    }

    [Theory]
    [InlineData("E5")]
    [InlineData("D9")]
    [InlineData("E9")]
    public void A_formula_other_cells_depend_on_is_not_replaced_alone(string at)
    {
        Action fill = () => TemplateFiller.Fill(FakeOfficialBlank.Build(), [Put(at, "x")], new FillOptions { Formulas = FormulaCells.Replace });

        fill.Should().Throw<WorkbookException>().Which.Message.Should().Contain("several cells share");
    }

    [Fact]
    public void The_workbook_is_told_to_recalculate_when_it_is_opened()
    {
        byte[] withSetting = TemplateFiller.Fill(FakeOfficialBlank.Build(), [Put("B3", "x")]).File;
        byte[] withoutSetting = TemplateFiller.Fill(
            FakeOfficialBlank.Build(parts => parts["xl/workbook.xml"] = FakeOfficialBlank.Text(
                System.Text.Encoding.UTF8.GetString(parts["xl/workbook.xml"]).Replace("<calcPr calcId=\"145621\"/>", "", StringComparison.Ordinal))),
            [Put("B3", "x")]).File;

        XElement kept = XElement.Parse(WorkbookFiles.PartText(withSetting, "xl/workbook.xml")).Elements().Last();
        kept.ToString().Should().Contain("fullCalcOnLoad=\"1\"").And.Contain("calcId=\"145621\"");
        XElement added = XElement.Parse(WorkbookFiles.PartText(withoutSetting, "xl/workbook.xml"));
        added.Elements().Select(element => element.Name.LocalName).Should().EndWith(["definedNames", "calcPr"]);
        added.Elements().Last().Attribute("fullCalcOnLoad")!.Value.Should().Be("1");
    }

    [Fact]
    public void Results_worked_out_for_the_empty_blank_are_cleared_unless_asked_to_stay()
    {
        byte[] blank = FakeOfficialBlank.Build();
        CellFill[] fills = [CellFill.At("Back", "B1", CellContent.Number(100))];

        CellValue kept = WorkbookContents.Read(
            TemplateFiller.Fill(blank, fills, new FillOptions { ClearFormulaResults = false }).File).Sheets[0]["C9"]!;
        SheetContents cleared = WorkbookContents.Read(
            TemplateFiller.Fill(blank, fills).File).Sheets[0];

        kept.Should().Be(new CellValue(null, 14, "SUM(C5:C6)"));
        cleared["C9"].Should().Be(new CellValue(null, null, "SUM(C5:C6)"));
        cleared["C5"].Should().Be(new CellValue(null, 10, null));
    }

    [Theory]
    [InlineData("Form 1", "C3", "Fill B3")]
    [InlineData("Form 2", "B3", "no sheet 'Form 2'")]
    public void A_place_that_cannot_be_filled_is_named(string sheet, string at, string problem)
    {
        Action fill = () => TemplateFiller.Fill(FakeOfficialBlank.Build(), [Put(at, "secret value", sheet)]);

        fill.Should().Throw<WorkbookException>().Which.Message.Should().Contain(problem).And.NotContain("secret");
    }

    [Fact]
    public void Two_values_for_one_cell_are_refused()
    {
        Action fill = () => TemplateFiller.Fill(
            FakeOfficialBlank.Build(), [Put("B3", "a"), CellFill.Named("SchoolName", CellContent.Text("b"))]);

        fill.Should().Throw<WorkbookException>().Which.Message.Should().Contain("filled twice");
    }

    [Fact]
    public void Each_page_of_a_drawn_form_fills_its_own_copy_of_the_blank()
    {
        byte[] blank = XlsxWriter.Write(FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(0)).Workbook);
        DrawnForm form = FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(5));

        byte[] page2 = TemplateFiller.Fill(blank, CellFill.FromPage(form, 2)).File;

        SheetContents sheet = WorkbookContents.Read(page2).Sheets.Single();
        sheet["B5"]!.Text.Should().Be("999900000004");
        sheet["B6"]!.Text.Should().Be("999900000005");
        sheet["B7"].Should().BeNull();
        sheet["B8"]!.Number.Should().Be(2);
    }

    [Fact]
    public void Filling_twice_the_same_way_gives_the_same_bytes()
    {
        byte[] blank = FakeOfficialBlank.Build();

        TemplateFiller.Fill(blank, [Put("B3", "x")]).File.Should().Equal(TemplateFiller.Fill(blank, [Put("B3", "x")]).File);
    }

    [Theory]
    [InlineData("E3", "1:6")]
    [InlineData("H3", null)]
    public void A_row_keeps_its_column_span_unless_a_cell_is_added_outside_it(string at, string? expected)
    {
        byte[] filled = TemplateFiller.Fill(FakeOfficialBlank.Build(), [CellFill.At("Form 1", CellAddress.Parse(at), CellContent.Number(1))]).File;

        XElement row = XDocument.Parse(WorkbookFiles.PartText(filled, "xl/worksheets/sheet1.xml").Trim())
            .Descendants().Single(element => element.Name.LocalName == "row" && (string?)element.Attribute("r") == "3");
        ((string?)row.Attribute("spans")).Should().Be(expected);
    }

    [Fact]
    public void A_workbook_without_a_formula_is_not_asked_to_recalculate()
    {
        byte[] blank = FakeOfficialBlank.Build(parts => parts["xl/worksheets/sheet1.xml"] = parts["xl/worksheets/sheet2.xml"]);

        byte[] filled = TemplateFiller.Fill(blank, [CellFill.At("Back", CellAddress.Parse("A1"), CellContent.Number(5))]).File;

        WorkbookFiles.Parts(filled)["xl/workbook.xml"].Should().Equal(WorkbookFiles.Parts(blank)["xl/workbook.xml"]);
    }
}
