using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

public class HostileWorkbookTests
{
    private static void ShouldBeRefused(byte[] file, string problem, WorkbookLimits? limits = null)
    {
        Action read = () => WorkbookContents.Read(file, limits);
        Action fill = () => TemplateFiller.Fill(file, [CellFill.At("Form 1", "B3", CellContent.Text("x"))], new FillOptions { Limits = limits ?? WorkbookLimits.Default });

        read.Should().Throw<WorkbookException>().Which.Message.Should().Contain(problem);
        fill.Should().Throw<WorkbookException>().Which.Message.Should().Contain(problem);
    }

    private static string Sheet(Func<string, string> change) => change(FakeOfficialBlank.Sheet1);

    [Fact]
    public void The_blank_these_tests_damage_is_read_when_it_is_whole()
    {
        WorkbookContents contents = WorkbookContents.Read(FakeOfficialBlank.Build());

        contents.Sheets.Select(sheet => sheet.Name).Should().Equal("Form 1", "Back");
        contents.Sheets[0]["A3"]!.Text.Should().Be("School name");
    }

    [Fact]
    public void A_part_that_unpacks_to_far_more_than_it_weighs_is_refused()
    {
        byte[] file = FakeOfficialBlank.Build(parts => parts["xl/media/bomb.png"] = new byte[5 * 1024 * 1024]);
        file.Length.Should().BeLessThan(20_000);

        ShouldBeRefused(file, "unpacks to more than the limit");
    }

    [Fact]
    public void A_file_that_lies_about_its_unpacked_size_is_refused()
    {
        byte[] file = FakeOfficialBlank.Build(parts => parts["xl/media/bomb.png"] = new byte[5 * 1024 * 1024]);
        byte[] honest = BitConverter.GetBytes(5 * 1024 * 1024);
        int changed = 0;
        for (int at = file.AsSpan().IndexOf(honest); at >= 0; at = file.AsSpan().IndexOf(honest))
        {
            BitConverter.GetBytes(10).CopyTo(file, at);
            changed++;
        }

        changed.Should().BeGreaterThan(0);

        Action read = () => WorkbookContents.Read(file);

        read.Should().Throw<WorkbookException>().Which.Message.Should().Contain("damaged");
    }

    [Fact]
    public void A_file_over_a_limit_is_refused()
    {
        byte[] file = FakeOfficialBlank.Build();

        ShouldBeRefused(file, "larger than the limit", new WorkbookLimits(MaxFileBytes: 100));
        ShouldBeRefused(file, "more parts than the limit", new WorkbookLimits(MaxEntries: 5));
        ShouldBeRefused(file, "unpacks to more than the limit", new WorkbookLimits(MaxEntryBytes: 1_000));
        ShouldBeRefused(file, "unpacks to more than the limit", new WorkbookLimits(MaxTotalBytes: 5_000));
    }

    [Theory]
    [InlineData("../evil.xml")]
    [InlineData("xl/../../evil.xml")]
    [InlineData("/etc/evil.xml")]
    [InlineData("xl\\..\\evil.xml")]
    [InlineData("C:evil.xml")]
    public void A_part_named_outside_the_workbook_is_refused(string name)
    {
        ShouldBeRefused(FakeOfficialBlank.Build(parts => parts[name] = [1]), "leads outside");
    }

    [Fact]
    public void Two_parts_with_one_name_are_refused()
    {
        ShouldBeRefused(FakeOfficialBlank.Build(parts => parts["XL/Workbook.xml"] = parts["xl/workbook.xml"]), "two parts with one name");
    }

    [Theory]
    [InlineData("<!DOCTYPE worksheet [<!ENTITY x \"boo\">]>")]
    [InlineData("<!DOCTYPE worksheet SYSTEM \"http://example.invalid/evil.dtd\">")]
    public void A_document_type_is_refused(string dtd)
    {
        string sheet = Sheet(xml => xml.Replace("<worksheet", dtd + "<worksheet", StringComparison.Ordinal));

        ShouldBeRefused(FakeOfficialBlank.Build(parts => parts["xl/worksheets/sheet1.xml"] = FakeOfficialBlank.Text(sheet)), "is not XML this will read");
    }

    [Fact]
    public void A_sheet_kept_outside_the_file_is_not_fetched()
    {
        ShouldBeRefused(
            FakeOfficialBlank.Build(parts => parts["xl/_rels/workbook.xml.rels"] = FakeOfficialBlank.Text(
                System.Text.Encoding.UTF8.GetString(parts["xl/_rels/workbook.xml.rels"]).Replace(
                    "Target=\"worksheets/sheet1.xml\"",
                    "Target=\"http://example.invalid/sheet1.xml\" TargetMode=\"External\"",
                    StringComparison.Ordinal))),
            "is not in the file");
    }

    [Theory]
    [InlineData("r=\"A3\"", "r=\"XFE3\"", "address that does not exist")]
    [InlineData("<v>0</v>", "<v>99</v>", "text that is not in the file")]
    [InlineData("ref=\"B3:D3\"", "ref=\"B3:\"", "merged range")]
    [InlineData("row r=\"3\"", "row r=\"-3\"", "not a whole number")]
    [InlineData("</worksheet>", "", "is not XML")]
    public void A_damaged_sheet_is_refused_with_a_reason(string right, string wrong, string problem)
    {
        string sheet = Sheet(xml => xml.Replace(right, wrong, StringComparison.Ordinal));
        sheet.Should().NotBe(FakeOfficialBlank.Sheet1);
        byte[] file = FakeOfficialBlank.Build(parts => parts["xl/worksheets/sheet1.xml"] = FakeOfficialBlank.Text(sheet));

        Action read = () => WorkbookContents.Read(file);

        read.Should().Throw<WorkbookException>().Which.Message.Should().Contain(problem);
    }

    [Fact]
    public void A_sheet_that_sets_more_columns_than_there_are_is_refused()
    {
        string sheet = Sheet(xml => xml.Replace(
            "<cols>", "<cols>" + string.Concat(Enumerable.Range(1, 40_000).Select(i => $"<col min=\"9\" max=\"9\" width=\"{i * 7919 % 100_003}\"/>")), StringComparison.Ordinal));

        byte[] file = FakeOfficialBlank.Build(parts => parts["xl/worksheets/sheet1.xml"] = FakeOfficialBlank.Text(sheet));

        Action read = () => WorkbookContents.Read(file);

        read.Should().Throw<WorkbookException>().Which.Message.Should().Contain("one column twice");
    }

    [Fact]
    public void A_small_file_of_very_many_empty_cells_is_refused()
    {
        string sheet = Sheet(xml => xml.Replace(
            "<row r=\"6\">",
            string.Concat(Enumerable.Range(1, 150).Select(row =>
                "<row>" + string.Concat(Enumerable.Range(1, 5_000).Select(i => $"<c s=\"{row * i * 7919L % 1_000}\"/>")) + "</row>")) + "<row r=\"600\">",
            StringComparison.Ordinal));

        ShouldBeRefused(FakeOfficialBlank.Build(parts => parts["xl/worksheets/sheet1.xml"] = FakeOfficialBlank.Text(sheet)), "more cells");
    }

    [Fact]
    public void One_element_of_very_many_attributes_is_refused_before_it_is_read()
    {
        string sheet = Sheet(xml => xml.Replace(
            "<worksheet ", "<worksheet " + string.Concat(Enumerable.Range(1, 200_000).Select(i => $"a{i:x}=\"\" ")), StringComparison.Ordinal));

        ShouldBeRefused(FakeOfficialBlank.Build(parts => parts["xl/worksheets/sheet1.xml"] = FakeOfficialBlank.Text(sheet)), "far too long");
    }

    [Fact]
    public void Two_sheets_kept_in_one_part_are_refused()
    {
        ShouldBeRefused(
            FakeOfficialBlank.Build(parts => parts["xl/_rels/workbook.xml.rels"] = FakeOfficialBlank.Text(
                System.Text.Encoding.UTF8.GetString(parts["xl/_rels/workbook.xml.rels"]).Replace(
                    "/xl/worksheets/sheet2.xml", "/xl/worksheets/sheet1.xml", StringComparison.Ordinal))),
            "same part");
    }

    [Fact]
    public void Text_longer_than_a_cell_holds_is_refused()
    {
        byte[] file = FakeOfficialBlank.Build(parts => parts["xl/sharedStrings.xml"] = FakeOfficialBlank.Text(
            System.Text.Encoding.UTF8.GetString(parts["xl/sharedStrings.xml"]).Replace("Remarks", new string('x', 32_768), StringComparison.Ordinal)));

        Action read = () => WorkbookContents.Read(file);

        read.Should().Throw<WorkbookException>().Which.Message.Should().Contain("longer than");
    }

    [Fact]
    public void A_file_that_is_not_a_workbook_is_refused()
    {
        ShouldBeRefused(FakeOfficialBlank.Text("not a workbook at all"), "not a workbook");
        ShouldBeRefused([], "not a workbook");
        ShouldBeRefused(WorkbookFiles.Zip([new("readme.txt", [1])]), "no part");
    }
}
