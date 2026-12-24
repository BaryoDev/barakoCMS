using System.Text;
using FluentAssertions;
using PhSchool.Rules.Forms.Blanks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

public sealed class BlankScanTests
{
    [Fact]
    public void Everything_left_in_a_blank_is_found_and_named_by_place_only()
    {
        IReadOnlyList<BlankFinding> found = BlankScan.Read(LeftoverBlank.Build());

        found.Select(finding => finding.ToString()).Should().BeEquivalentTo(
            "Number Form!A6",
            "InHiddenRowOrColumn Form!A4",
            "InHiddenRowOrColumn Form!D5",
            "OutsidePrintArea Form!F5",
            "Comment Form!B1",
            "PersonalProperty Form!comment author",
            "TextOnHiddenSheet #2!A1:A3",
            "TextOnHiddenSheet #2!B3:C3",
            "NumberOnHiddenSheet #2!B1:B2",
            "AddressOrLongNumber #2!B3:C3",
            "SavedResultOnHiddenSheet #2!C2",
            "Link #2!rId9",
            "PersonalProperty title",
            "PersonalProperty creator",
            "PersonalProperty lastModifiedBy",
            "PersonalProperty Company",
            "PersonalProperty Manager",
            "SavedPath xl/workbook.xml",
            "SavedPath xl/externalLinks/_rels/externalLink1.xml.rels",
            "Part xl/externalLinks/externalLink1.xml");
        string said = string.Join('\n', found);
        LeftoverBlank.Secrets.Should().NotBeEmpty();
        LeftoverBlank.Secrets.Should().OnlyContain(secret => !said.Contains(secret));
    }

    [Theory]
    [InlineData("docProps/thumbnail.jpeg")]
    [InlineData("xl/persons/person.xml")]
    [InlineData("xl/embeddings/oleObject1.bin")]
    [InlineData("docProps/custom.xml")]
    public void A_part_that_may_hold_a_copy_of_data_is_named(string part)
    {
        byte[] file = LeftoverBlank.Build(parts => parts[part] = Encoding.UTF8.GetBytes("<x/>"));

        BlankScan.Read(file).Should().Contain(new BlankFinding(FindingKind.Part, null, part));
    }

    [Fact]
    public void Text_no_cell_uses_is_found_by_its_number()
    {
        byte[] file = LeftoverBlank.Build(parts => parts["xl/sharedStrings.xml"] = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(parts["xl/sharedStrings.xml"]).Replace("</sst>", "<si><t>LEFTOVER TWO</t></si></sst>")));

        BlankScan.Read(file).Should().ContainSingle(finding => finding.Kind == FindingKind.UnusedText)
            .Which.ToString().Should().Be("UnusedText shared text 4");
    }

    [Fact]
    public void A_form_with_nothing_left_in_it_gives_no_finding()
    {
        byte[] file = FakeOfficialBlank.Build(parts =>
        {
            parts["xl/workbook.xml"] = Encoding.UTF8.GetBytes("""
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Form" sheetId="1" r:id="rId1"/></sheets></workbook>
                """);
            parts["xl/sharedStrings.xml"] = Encoding.UTF8.GetBytes("""<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"/>""");
            parts["xl/worksheets/sheet1.xml"] = Encoding.UTF8.GetBytes("""
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>Name</t></is></c><c r="B1" s="1"/></row></sheetData></worksheet>
                """);
        });

        BlankScan.Read(file).Should().BeEmpty();
    }
}
