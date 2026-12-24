using System.IO.Compression;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

public class XlsxWriterTests
{
    private static byte[] WriteCells(params (string At, CellContent Content)[] cells)
    {
        List<RowModel> rows = [.. cells
            .Select(cell => new CellModel(CellAddress.Parse(cell.At), cell.Content, CellStyle.Plain))
            .GroupBy(cell => cell.At.Row)
            .Select(row => new RowModel(row.Key, null, [.. row]))];
        return XlsxWriter.Write(new WorkbookModel([new SheetModel("One", SampleForm.A4, [], rows, [], [])]));
    }

    [Fact]
    public async Task The_same_form_gives_the_same_bytes_at_another_time()
    {
        byte[] first = XlsxWriter.Write(FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(7)).Workbook);
        await Task.Delay(TimeSpan.FromSeconds(2.1), TestContext.Current.CancellationToken);

        byte[] second = XlsxWriter.Write(FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(7)).Workbook);

        second.Should().Equal(first);
        using ZipArchive zip = new(new MemoryStream(first));
        zip.Entries.Should().NotBeEmpty();
        zip.Entries.Should().OnlyContain(entry => entry.LastWriteTime.Year == 1980);
    }

    [Theory]
    [InlineData("009999000001")]
    [InlineData("999900000001")]
    [InlineData("=1+1")]
    [InlineData("=HYPERLINK(\"http://example.invalid\")")]
    [InlineData("+639990000000")]
    [InlineData("-5")]
    [InlineData("@SUM(A1)")]
    [InlineData("  spaces kept  ")]
    [InlineData("two\nlines")]
    [InlineData("a <b> & \"c\"")]
    [InlineData("Peñafrancia")]
    [InlineData("control \u0001 and _x0001_ and _x")]
    [InlineData("half a pair \ud83d")]
    public void Text_stays_text_exactly(string text)
    {
        byte[] file = WriteCells(("A1", CellContent.Text(text)));

        WorkbookContents.Read(file).Sheets[0]["A1"].Should().Be(new CellValue(text, null, null));
        WorkbookFiles.PartText(file, "xl/worksheets/sheet1.xml").Should().Contain("t=\"inlineStr\"").And.NotContain("<f");
    }

    [Theory]
    [InlineData("=1+1", true)]
    [InlineData("+1", true)]
    [InlineData("-1", true)]
    [InlineData("@A1", true)]
    [InlineData("999900000001", false)]
    public void Text_that_looks_like_a_formula_is_marked_so_editing_it_does_not_make_it_one(string text, bool marked)
    {
        string styles = WorkbookFiles.PartText(WriteCells(("A1", CellContent.Text(text))), "xl/styles.xml");

        styles.Contains("quotePrefix=\"1\"", StringComparison.Ordinal).Should().Be(marked);
        styles.Should().Contain("numFmtId=\"49\"");
    }

    [Fact]
    public void Numbers_are_stored_as_numbers()
    {
        WorkbookContents contents = WorkbookContents.Read(WriteCells(("A1", CellContent.Number(1234.50m)), ("B1", CellContent.Number(0))));

        contents.Sheets[0]["A1"].Should().Be(new CellValue(null, 1234.5, null));
        contents.Sheets[0]["B1"].Should().Be(new CellValue(null, 0, null));
    }

    [Fact]
    public void A_number_a_spreadsheet_would_change_is_refused()
    {
        Action write = () => WriteCells(("A1", CellContent.Number(1234567890123456m)));

        write.Should().Throw<WorkbookException>().Which.Message.Should().Contain("One!A1").And.NotContain("1234567890123456");
    }

    [Fact]
    public void Layout_details_reach_the_workbook()
    {
        byte[] file = XlsxWriter.Write(FormDrawer.Draw(SampleForm.Layout, SampleForm.Data(2)).Workbook);
        string sheet = WorkbookFiles.PartText(file, "xl/worksheets/sheet1.xml");
        string styles = WorkbookFiles.PartText(file, "xl/styles.xml");

        sheet.Should().Contain("<pageSetup paperSize=\"14\" fitToWidth=\"1\" fitToHeight=\"0\" orientation=\"landscape\" />");
        sheet.Should().Contain("fitToPage=\"1\"").And.Contain("ht=\"24\" customHeight=\"1\"").And.Contain("left=\"0.25\"");
        styles.Should().Contain("textRotation=\"90\"").And.Contain("wrapText=\"1\"").And.Contain("rgb=\"FFD9E1F2\"");
        styles.Should().Contain("formatCode=\"#,##0.00\"").And.Contain("<sz val=\"14\" />").And.Contain("<left style=\"thin\">");

        SheetContents read = WorkbookContents.Read(file).Sheets.Single();
        read.WidthOf(3).Should().Be(24.5);
        read.Merges.Should().Equal(CellRange.Parse("A1:F1"));
    }

    [Fact]
    public void A_form_of_several_pages_has_page_breaks_and_a_scale_instead_of_fitting()
    {
        SheetLayout wide = SampleForm.Layout.Sheets[0] with { Columns = [new ColumnLayout("A:F", 60)] };
        FormLayout layout = SampleForm.Layout with { Sheets = [wide] };

        byte[] file = XlsxWriter.Write(FormDrawer.Draw(layout, SampleForm.Data(7)).Workbook);
        string sheet = WorkbookFiles.PartText(file, "xl/worksheets/sheet1.xml");

        // 13 inches less two margins of 0.25, over 6 columns of 60 characters of 7.42 pixels at 96 to the inch.
        sheet.Should().Contain("scale=\"44\"").And.NotContain("fitToPage");
        sheet.Should().Contain("<rowBreaks count=\"2\" manualBreakCount=\"2\"><brk id=\"9\"").And.Contain("<brk id=\"18\"");
    }

    [Fact]
    public void A_workbook_can_have_several_sheets_in_order()
    {
        SheetModel front = new("Front", SampleForm.A4, [], [], [], []);

        byte[] file = XlsxWriter.Write(new WorkbookModel([front, front with { Name = "Back" }]));

        WorkbookContents.Read(file).Sheets.Select(sheet => sheet.Name).Should().Equal("Front", "Back");
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData("a name that is longer than thirty one")]
    [InlineData("front")]
    public void A_sheet_name_a_spreadsheet_refuses_is_refused(string name)
    {
        SheetModel front = new("Front", SampleForm.A4, [], [], [], []);

        Action write = () => XlsxWriter.Write(new WorkbookModel([front, front with { Name = name }]));

        write.Should().Throw<WorkbookException>();
    }
}
