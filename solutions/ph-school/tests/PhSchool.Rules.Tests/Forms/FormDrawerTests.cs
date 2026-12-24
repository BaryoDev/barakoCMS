using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

public class FormDrawerTests
{
    private static SheetModel Draw(int learners) => FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(learners)).Workbook.Sheets.Single();

    [Fact]
    public void Values_land_in_the_cells_the_layout_binds_them_to()
    {
        DrawnForm form = FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(2));
        SheetModel sheet = form.Workbook.Sheets.Single();

        form.Problems.Should().BeEmpty();
        sheet.Cell("A2").DisplayText.Should().Be("School: Paaralang Kathang-isip, page 1 of 1");
        sheet.Cell("F2").DisplayText.Should().Be("07/05/2027");
        sheet.Cell("B5").Content.Should().Be(new TextContent("999900000001"));
        sheet.Cell("A6").Content.Should().Be(new NumberContent(2));
        sheet.Cell("D4").DisplayText.Should().Be("M");
        sheet.Cell("F4").DisplayText.Should().Be("W");
        sheet.Cell("F6").Content.Should().Be(new NumberContent(2));
    }

    [Fact]
    public void Unused_rows_of_a_page_are_drawn_blank_with_their_grid()
    {
        SheetModel sheet = Draw(2);

        sheet.Cell("A7").Content.Should().Be(CellContent.Empty);
        sheet.Cell("B7").Style.Border.Should().Be(BorderLine.Thin);
        sheet.PageBreaksAfterRows.Should().BeEmpty();
        sheet.Rows.Should().HaveCount(9);
    }

    [Fact]
    public void A_long_list_continues_on_a_new_page_under_a_continued_header()
    {
        SheetModel sheet = Draw(7);

        sheet.PageBreaksAfterRows.Should().Equal(9, 18);
        sheet.Cell("A1").DisplayText.Should().Be("SAMPLE REGISTER");
        sheet.Cell("A10").DisplayText.Should().Be("SAMPLE REGISTER (continued)");
        sheet.Cell("A11").DisplayText.Should().Be("School: Paaralang Kathang-isip, page 2 of 3");
        sheet.Cell("A14").Content.Should().Be(new NumberContent(4));
        sheet.Cell("B23").Content.Should().Be(new TextContent("999900000007"));
        sheet.Merges.Select(merge => merge.ToString()).Should().Equal("A1:F1", "A10:F10", "A19:F19");
        sheet.Rows.Single(row => row.Number == 14).Height.Should().Be(18);
        sheet.Rows.Single(row => row.Number == 15).Height.Should().Be(18);
    }

    [Fact]
    public void A_full_page_does_not_start_an_empty_one()
    {
        Draw(6).PageBreaksAfterRows.Should().Equal(9);
    }

    [Fact]
    public void Page_running_and_grand_totals_each_count_their_own_items()
    {
        SheetModel sheet = Draw(7);

        sheet.Cell("B8").Content.Should().Be(new NumberContent(3));
        sheet.Cell("B26").Content.Should().Be(new NumberContent(1));
        sheet.Cell("C8").Content.Should().Be(new NumberContent(300.30m));
        sheet.Cell("C17").Content.Should().Be(new NumberContent(600.60m));
        sheet.Cell("C27").DisplayText.Should().Be("700.70");
        sheet.Cell("F17").Content.Should().Be(new NumberContent(4 + 5 + 6));
    }

    [Fact]
    public void A_cell_for_the_last_page_is_only_on_the_last_page()
    {
        SheetModel sheet = Draw(7);

        sheet.Rows.SelectMany(row => row.Cells).Where(cell => cell.DisplayText == "Grand total")
            .Should().ContainSingle().Which.At.ToString().Should().Be("A27");
    }

    [Fact]
    public void A_total_of_values_nobody_recorded_is_blank_and_not_zero()
    {
        SheetModel sheet = Draw(2);

        sheet.Cell("D8").Content.Should().Be(new NumberContent(2));
        sheet.Cell("E8").Content.Should().Be(CellContent.Empty);
    }

    [Fact]
    public void Text_inside_a_total_is_reported()
    {
        FormObject odd = FormData.Object(
            ("lrn", FormData.Blank), ("name", FormData.Blank), ("fee", FormData.Text("free")), ("marks", FormData.Blank));

        DrawnForm form = FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(0, ("learners", FormData.List([odd]))));

        form.Problems.Should().NotBeEmpty();
        form.Problems.Should().OnlyContain(problem => problem.Kind == DrawProblemKind.NotANumber && problem.Path == "fee");
    }

    [Fact]
    public void A_path_the_data_does_not_have_is_reported_once_and_left_blank()
    {
        FormObject noLrn = FormData.Object(
            ("name", FormData.Text("Invented Learner")), ("fee", FormData.Blank), ("marks", FormData.List([])));

        DrawnForm form = FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(0, ("learners", FormData.List([noLrn, noLrn]))));

        form.Problems.Should().ContainSingle()
            .Which.Should().Be(new DrawProblem(DrawProblemKind.MissingPath, "Register", "B5", "lrn"));
        form.Workbook.Sheets[0].Cell("B5").Content.Should().Be(CellContent.Empty);
    }

    [Fact]
    public void A_list_longer_than_the_columns_it_is_given_is_reported()
    {
        FormList days = FormData.List([FormData.Text("M"), FormData.Text("T"), FormData.Text("W"), FormData.Text("TH")]);

        DrawnForm form = FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(1, ("days", days)));

        form.Problems.Should().ContainSingle()
            .Which.Should().Be(new DrawProblem(DrawProblemKind.TooManyItems, "Register", "D4", "days.*"));
    }

    [Fact]
    public void Rows_left_off_a_page_are_taken_out_and_the_rest_move_up()
    {
        FormLayout layout = SampleForm.With(new SheetLayout(
            "One",
            SampleForm.A4,
            Rows: [new RowLayout(1, On: PagePart.First), new RowLayout(5, On: PagePart.Last)],
            Cells: [new CellLayout("A1", "Letterhead"), new CellLayout("A2", "Heading"), new CellLayout("A5", "Signature")],
            Blocks:
            [
                new BlockLayout("items", "items", 3, 2, [new CellLayout("A3", Bind: "name")], KeepEmptyRows: false),
            ]));
        FormObject data = FormData.Object(("items", FormData.List(
            new[] { "a", "b", "c" }.Select(name => FormData.Object(("name", FormData.Text(name)))))));

        SheetModel sheet = FormDrawer.Draw(layout, data).Workbook.Sheets.Single();

        sheet.Rows.SelectMany(row => row.Cells).Select(cell => $"{cell.At} {cell.DisplayText}")
            .Should().Equal("A1 Letterhead", "A2 Heading", "A3 a", "A4 b", "A5 Heading", "A6 c", "A7 Signature");
        sheet.PageBreaksAfterRows.Should().Equal(4);
    }

    [Fact]
    public void An_item_may_take_several_rows_with_its_own_merges()
    {
        FormLayout layout = SampleForm.With(
            new SheetLayout(
                "One",
                SampleForm.A4,
                Blocks:
                [
                    new BlockLayout(
                        "items",
                        "items",
                        2,
                        2,
                        [new CellLayout("A2", Bind: "name", Style: "grid"), new CellLayout("B3", Bind: "/title")],
                        RowsPerItem: 2,
                        Merges: ["A2:A3"]),
                ]),
            ("grid", new CellStyle(Border: BorderLine.Thin)));
        FormObject data = FormData.Object(
            ("title", FormData.Text("From the top")),
            ("items", FormData.List([FormData.Object(("name", FormData.Text("a"))), FormData.Object(("name", FormData.Text("b")))])));

        SheetModel sheet = FormDrawer.Draw(layout, data).Workbook.Sheets.Single();

        sheet.Cell("A4").DisplayText.Should().Be("b");
        sheet.Cell("B5").DisplayText.Should().Be("From the top");
        sheet.Merges.Select(merge => merge.ToString()).Should().Equal("A2:A3", "A4:A5");
        sheet.Cell("A5").Style.Border.Should().Be(BorderLine.Thin, "the border of a merged range is drawn from every cell under it");
        sheet.MergeStartingAt(CellAddress.Parse("A4")).Should().Be(CellRange.Parse("A4:A5"));
        sheet.IsCoveredByMerge(CellAddress.Parse("A5")).Should().BeTrue();
        sheet.IsCoveredByMerge(CellAddress.Parse("A4")).Should().BeFalse();
    }

    [Fact]
    public void Bound_cells_keep_the_address_they_have_on_one_page()
    {
        DrawnForm form = FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(4));

        form.BoundCells.Should().ContainSingle(cell => cell.Page == 2 && cell.At == CellAddress.Parse("B5"))
            .Which.Should().Be(new BoundCell(
                "Register", 2, CellAddress.Parse("B5"), CellAddress.Parse("B14"), new TextContent("999900000004")));
    }

    [Fact]
    public void Text_longer_than_a_cell_holds_is_cut_and_reported_and_the_form_is_still_written()
    {
        FormObject school = FormData.Object(("name", FormData.Text(new string('x', 40_000))));

        DrawnForm form = FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(1, ("school", school)));

        form.Problems.Should().ContainSingle().Which.At.Should().Be("A2");
        WorkbookContents.Read(XlsxWriter.Write(form.Workbook)).Sheets[0]["A2"]!.Text.Should().HaveLength(32_767);
    }

    [Fact]
    public void A_doubled_brace_in_a_template_is_a_brace()
    {
        FormLayout layout = SampleForm.With(new SheetLayout("One", SampleForm.A4, Cells: [new CellLayout("A1", Template: "{{{n}}}")]));

        SheetModel sheet = FormDrawer.Draw(layout, FormData.Object(("n", FormData.Number(1.50m)))).Workbook.Sheets.Single();

        sheet.Cell("A1").DisplayText.Should().Be("{1.5}");
    }
}
