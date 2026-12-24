using System.Text;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

public class WorkbookComparerTests
{
    private static byte[] Changed(string right, string wrong, string part = "xl/worksheets/sheet1.xml") => FakeOfficialBlank.Build(parts =>
    {
        string text = Encoding.UTF8.GetString(parts[part]);
        text.Should().Contain(right);
        parts[part] = FakeOfficialBlank.Text(text.Replace(right, wrong, StringComparison.Ordinal));
    });

    private static IReadOnlyList<WorkbookDifference> Compare(byte[] second, CompareOptions? options = null) =>
        WorkbookComparer.Compare(FakeOfficialBlank.Build(), second, options);

    [Fact]
    public void A_workbook_does_not_differ_from_itself()
    {
        WorkbookContents.Read(FakeOfficialBlank.Build()).Sheets[0].Cells.Should().NotBeEmpty();

        Compare(FakeOfficialBlank.Build()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("<c r=\"A6\"><v>2</v></c>", "<c r=\"A6\"><v>3</v></c>", "A6", WorkbookDifferenceKind.Number, "2", "3")]
    [InlineData("<c r=\"A6\"><v>2</v></c>", "<c r=\"A6\"/>", "A6", WorkbookDifferenceKind.Number, "2", "")]
    [InlineData("<c r=\"A6\"><v>2</v></c>", "<c r=\"A6\" t=\"str\"><v>2</v></c>", "A6", WorkbookDifferenceKind.TextAgainstNumber, "2", "2")]
    [InlineData("SUM(C5:C6)", "SUM(C5:C7)", "C9", WorkbookDifferenceKind.Formula, "SUM(C5:C6)", "SUM(C5:C7)")]
    [InlineData("ref=\"B3:D3\"", "ref=\"B3:E3\"", "B3:D3", WorkbookDifferenceKind.Merge, "B3:D3", "")]
    [InlineData("width=\"30.5\"", "width=\"31\"", "B", WorkbookDifferenceKind.ColumnWidth, "30.5", "31")]
    [InlineData("width=\"0\" hidden=\"1\"", "width=\"5\"", "H:XFD", WorkbookDifferenceKind.ColumnWidth, "0", "5")]
    public void One_change_is_named_with_its_place(
        string right, string wrong, string at, WorkbookDifferenceKind kind, string first, string second)
    {
        IReadOnlyList<WorkbookDifference> differences = Compare(Changed(right, wrong));

        differences.Should().HaveCount(kind == WorkbookDifferenceKind.Merge ? 2 : 1);
        differences[0].Should().Be(new WorkbookDifference("Form 1", at, kind, first, second));
    }

    [Fact]
    public void Changed_text_is_found_wherever_it_is_used()
    {
        Compare(Changed("Remarks", "REMARKS", "xl/sharedStrings.xml"))
            .Should().Equal(new WorkbookDifference("Back", "A3", WorkbookDifferenceKind.Text, "Remarks", "REMARKS"));
    }

    [Fact]
    public void Input_cells_can_be_left_out_of_the_comparison()
    {
        byte[] blank = FakeOfficialBlank.Build();
        byte[] filled = TemplateFiller.Fill(blank, [
            CellFill.At("Form 1", "B3", CellContent.Text("x")),
            CellFill.At("Form 1", "A5", CellContent.Text("y")),
            CellFill.At("Back", "B3", CellContent.Text("z"))]).File;

        WorkbookComparer.Compare(blank, filled).Should().HaveCount(3);
        WorkbookComparer.Compare(blank, filled, new CompareOptions { IgnoreCells = ["'Form 1'!A3:B5"] })
            .Should().ContainSingle().Which.Sheet.Should().Be("Back");
        WorkbookComparer.Compare(blank, filled, new CompareOptions { IgnoreCells = ["B3"] })
            .Should().ContainSingle().Which.At.Should().Be("A5");
    }

    [Fact]
    public void A_sheet_only_one_workbook_has_is_a_difference()
    {
        byte[] renamed = Changed("name=\"Back\"", "name=\"Reverse\"", "xl/workbook.xml");

        Compare(renamed).Should().Equal(
            new WorkbookDifference("Back", null, WorkbookDifferenceKind.Sheet, "Back", ""),
            new WorkbookDifference("Reverse", null, WorkbookDifferenceKind.Sheet, "", "Reverse"));
        Compare(renamed, new CompareOptions { MatchSheetsByPosition = true }).Should().BeEmpty();
    }

    [Fact]
    public void Spacing_counts_unless_it_is_ignored()
    {
        byte[] spaced = Changed("<t>INVENTED FORM</t>", "<t xml:space=\"preserve\">INVENTED\n FORM </t>", "xl/sharedStrings.xml");

        Compare(spaced).Should().ContainSingle().Which.Kind.Should().Be(WorkbookDifferenceKind.Text);
        Compare(spaced, new CompareOptions { IgnoreSpacing = true }).Should().BeEmpty();
    }

    [Fact]
    public void A_width_for_every_single_column_is_compared()
    {
        byte[] Widths(double odd) => XlsxWriter.Write(new WorkbookModel([new SheetModel(
            "One", SampleForm.A4, [.. Enumerable.Range(1, CellAddress.MaxColumn).Select(i => new ColumnWidth(i, i, i % 2 == 0 ? 5 : odd))], [], [], [])]));

        IReadOnlyList<WorkbookDifference> differences = WorkbookComparer.Compare(Widths(6), Widths(7));

        differences.Should().HaveCount(CellAddress.MaxColumn / 2);
        differences[^1].Should().Be(new WorkbookDifference("One", "XFC", WorkbookDifferenceKind.ColumnWidth, "6", "7"));
    }

    [Fact]
    public void A_formula_not_worked_out_yet_does_not_differ_from_the_same_formula_with_a_result()
    {
        byte[] waiting = Changed("<f>SUM(C5:C6)</f><v>14</v>", "<f>SUM(C5:C6)</f>");

        Compare(waiting).Should().BeEmpty();
        Compare(Changed("<f>SUM(C5:C6)</f><v>14</v>", "<f>SUM(C5:C6)</f><v>15</v>")).Should().ContainSingle();
    }

    [Fact]
    public void The_noise_of_a_stored_fraction_is_not_a_difference()
    {
        WorkbookComparer.Compare(
            Changed("<v>10</v></c><c r=\"E5\"", "<v>0.1</v></c><c r=\"E5\""),
            Changed("<v>10</v></c><c r=\"E5\"", "<v>0.10000000000000001</v></c><c r=\"E5\"")).Should().BeEmpty();
    }
}
