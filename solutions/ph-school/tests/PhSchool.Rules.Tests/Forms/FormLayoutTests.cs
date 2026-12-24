using FluentAssertions;
using PhSchool.Rules.Forms;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

public class FormLayoutTests
{
    [Fact]
    public void A_layout_survives_being_written_and_read_again()
    {
        FormLayout layout = SampleForm.Layout;

        FormLayout again = FormLayout.Parse(layout.ToJson());

        again.Should().BeEquivalentTo(layout, options => options.WithStrictOrdering().ComparingByMembers<FormLayout>());
        again.Styles["money"].Decimals.Should().Be(2);
        again.Sheets[0].Blocks[0].ItemsPerPage.Should().Be(3);
    }

    [Fact]
    public void A_layout_is_not_compared_with_the_official_blank_until_it_says_so()
    {
        SampleForm.Layout.ComparedWithOfficialBlank.Should().BeFalse();
        SampleForm.Layout.Source.Status.Should().Be(RuleStatus.Assumption);
    }

    [Fact]
    public void Parts_left_out_of_the_json_take_their_defaults()
    {
        FormLayout layout = SampleForm.Layout;

        layout.Sheets[0].Page.FitToWidth.Should().BeTrue();
        layout.Sheets[0].Page.Margins.Top.Should().Be(0.5);
        layout.Sheets[0].Blocks[0].KeepEmptyRows.Should().BeTrue();
        layout.Sheets[0].Blocks[0].Merges.Should().BeEmpty();
        layout.Sheets[0].Cells[2].Across.Should().Be(1);
    }

    [Fact]
    public void A_misspelled_property_is_refused()
    {
        string json = SampleForm.Json.Replace("\"itemsPerPage\"", "\"itemPerPage\"", StringComparison.Ordinal);

        Action parse = () => FormLayout.Parse(json);

        parse.Should().Throw<FormLayoutException>().Which.Problems.Should().ContainSingle().Which.Should().Contain("itemPerPage");
    }

    [Fact]
    public void A_layout_without_a_source_is_refused()
    {
        string json = SampleForm.Json.Replace("\"source\"", "\"comment\"", StringComparison.Ordinal);

        Action parse = () => FormLayout.Parse(json);

        parse.Should().Throw<FormLayoutException>();
    }

    [Theory]
    [InlineData("\"style\": \"tall\"", "\"style\": \"tal\"", "style 'tal'")]
    [InlineData("\"at\": \"A9\"", "\"at\": \"9A\"", "'9A' is not a cell address")]
    [InlineData("\"at\": \"A4\"", "\"at\": \"A5\"", "A5 is where block 'boys' puts its items")]
    [InlineData("\"at\": \"A5\"", "\"at\": \"A6\"", "A6 is outside the first item")]
    [InlineData("\"on\": \"Continued\"", "\"on\": \"Last\"", "A1 is described twice")]
    [InlineData("\"at\": \"A2\"", "\"at\": \"C1\"", "A1:F1 would hide a cell")]
    [InlineData("\"blocks\": [ \"boys\" ], \"scope\"", "\"blocks\": [ \"girls\" ], \"scope\"", "block 'girls'")]
    [InlineData("{#pages}", "{#pages", "brace")]
    [InlineData("\"fill\": \"#D9E1F2\"", "\"fill\": \"blue\"", "#RRGGBB")]
    [InlineData("\"columns\": \"B:C\"", "\"columns\": \"C:B\"", "'C:B'")]
    [InlineData("\"name\": \"Register\"", "\"name\": \"Register/1\"", "Sheet name")]
    [InlineData("\"text\": \"No.\"", "\"text\": \"No.\", \"bind\": \"x\"", "more than one of")]
    public void A_mistake_in_a_layout_is_named(string right, string wrong, string problem)
    {
        SampleForm.Json.Should().Contain(right);
        string json = SampleForm.Json.Replace(right, wrong, StringComparison.Ordinal);

        Action parse = () => FormLayout.Parse(json);

        parse.Should().Throw<FormLayoutException>().Which.Message.Should().Contain(problem);
    }

    [Fact]
    public void Merges_that_overlap_are_refused()
    {
        FormLayout layout = SampleForm.With(new SheetLayout("One", SampleForm.A4, Merges: ["A1:C2", "C2:D3"]));

        layout.Check().Should().ContainSingle().Which.Should().Contain("C2:D3 overlaps");
    }

    [Fact]
    public void Two_widths_for_one_column_are_refused()
    {
        FormLayout layout = SampleForm.With(new SheetLayout(
            "One", SampleForm.A4, Columns: [new ColumnLayout("A:C", 5), new ColumnLayout("C", 6)]));

        layout.Check().Should().ContainSingle().Which.Should().Contain("two widths");
    }

    [Fact]
    public void Blocks_that_share_rows_are_refused()
    {
        FormLayout layout = SampleForm.With(new SheetLayout(
            "One",
            SampleForm.A4,
            Blocks: [new BlockLayout("a", "a", 1, 5, []), new BlockLayout("b", "b", 5, 5, [])]));

        layout.Check().Should().ContainSingle().Which.Should().Contain("share rows");
    }

    [Theory]
    [InlineData("A1", 1, 1)]
    [InlineData("$AB$12", 28, 12)]
    [InlineData("XFD1048576", 16384, 1048576)]
    public void An_address_reads_and_writes_the_same_cell(string text, int column, int row)
    {
        CellAddress.Parse(text).Should().Be(new CellAddress(column, row));
        CellAddress.Parse(text).ToString().Should().Be(text.Replace("$", "", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("A")]
    [InlineData("1")]
    [InlineData("A0")]
    [InlineData("XFE1")]
    [InlineData("A1048577")]
    [InlineData("A-1")]
    [InlineData("A1 ")]
    public void Text_that_is_not_a_cell_is_not_an_address(string text)
    {
        CellAddress.TryParse(text, out _).Should().BeFalse();
    }

    [Fact]
    public void A_fixed_cell_may_stand_beside_a_list_whose_rows_always_stay()
    {
        string json = SampleForm.Json.Replace("{ \"at\": \"A4\", \"text\": \"No.\" }", "{ \"at\": \"A4\", \"text\": \"No.\" }, { \"at\": \"H6\", \"text\": \"Summary\" }", StringComparison.Ordinal);
        json.Should().Contain("Summary");

        DrawnForm form = FormDrawer.Draw(FormLayout.Parse(json), SampleForm.Data(2));

        form.Workbook.Sheets[0].Cell("H6").Content.Should().Be(CellContent.Text("Summary"));
        Action leavesRowsOut = () => FormLayout.Parse(json.Replace("\"itemsPerPage\": 3", "\"itemsPerPage\": 3, \"keepEmptyRows\": false", StringComparison.Ordinal));
        leavesRowsOut.Should().Throw<FormLayoutException>().Which.Message.Should().Contain("H6 is in the rows of a block");
    }
}
