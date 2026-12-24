using System.Text;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>An invented blank in which somebody left things: every kind of place a real one was found to have.</summary>
internal static class LeftoverBlank
{
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    /// <summary>What must never come out in a message, a finding or a filled copy.</summary>
    public static IReadOnlyList<string> Secrets { get; } =
        ["LEFTOVER", "Nickname", "AUTHOR", "LINKER", "EDITOR", "COMPANY", "MANAGER", "9999000012", "sample@halimbawa", "4321", "8765"];

    /// <summary>
    /// Shared texts: 0 and 1 are printed on the form, 2 is a leftover, 3 is a leftover printed elsewhere too,
    /// 4 is used by no cell.
    /// </summary>
    public static byte[] Build(Action<Dictionary<string, byte[]>>? change = null) => FakeOfficialBlank.Build(parts =>
    {
        parts["xl/workbook.xml"] = Text($"""
            <workbook xmlns="{Main}" xmlns:r="{Office}" xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"><mc:AlternateContent><mc:Choice Requires="x15"><x15ac:absPath url="C:\Users\AUTHOR\" xmlns:x15ac="http://schemas.microsoft.com/office/spreadsheetml/2010/11/ac"/></mc:Choice></mc:AlternateContent><sheets><sheet name="Form" sheetId="1" r:id="rId1"/><sheet name="Nickname" sheetId="2" state="veryHidden" r:id="rId2"/></sheets><definedNames><definedName name="_xlnm.Print_Area" localSheetId="0">Form!$A$1:$D$20</definedName></definedNames></workbook>
            """);
        parts["xl/sharedStrings.xml"] = Text($"""
            <sst xmlns="{Main}"><si><t>School</t></si><si><t xml:space="preserve">Page __ of ____</t></si><si><t>LEFTOVER ONE</t></si><si><t>Male</t></si></sst>
            """);
        parts["xl/worksheets/sheet1.xml"] = Text($"""
            <worksheet xmlns="{Main}"><cols><col min="4" max="4" width="0.2" customWidth="1"/></cols><sheetData>
            <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" s="2"/></row>
            <row r="2"><c r="A2" t="s"><v>1</v></c><c r="B2" t="s"><v>3</v></c></row>
            <row r="4" ht="2"><c r="A4" t="inlineStr"><is><t>tiny row</t></is></c></row>
            <row r="5"><c r="D5" t="inlineStr"><is><t>tiny column</t></is></c><c r="F5" t="inlineStr"><is><t>beside the page</t></is></c></row>
            <row r="6"><c r="A6"><v>1</v></c><c r="B6"><f>1+1</f><v>2</v></c></row>
            </sheetData></worksheet>
            """);
        parts["xl/worksheets/sheet2.xml"] = Text($"""
            <worksheet xmlns="{Main}"><sheetData>
            <row r="1"><c r="A1" t="inlineStr"><is><t>List heading</t></is></c><c r="B1"><v>5</v></c></row>
            <row r="2"><c r="A2" t="s"><v>2</v></c><c r="B2"><v>4321</v></c><c r="C2" s="1"><f>B2*2+123</f><v>8765</v></c></row>
            <row r="3"><c r="A3" t="s"><v>3</v></c><c r="B3" t="inlineStr"><is><t>LRN 999900001234</t></is></c><c r="C3" t="inlineStr"><is><t>sample@halimbawa</t></is></c></row>
            </sheetData></worksheet>
            """);
        parts["xl/worksheets/_rels/sheet1.xml.rels"] = Text($"""
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId7" Type="{Office}/comments" Target="../comments1.xml"/></Relationships>
            """);
        parts["xl/worksheets/_rels/sheet2.xml.rels"] = Text($"""
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId9" Type="{Office}/hyperlink" Target="mailto:sample@halimbawa" TargetMode="External"/></Relationships>
            """);
        parts["xl/comments1.xml"] = Text($"""
            <comments xmlns="{Main}"><authors><author>AUTHOR</author></authors><commentList><comment ref="B1" authorId="0"><text><r><t>AUTHOR:</t></r><r><t xml:space="preserve"> Write the full name</t></r></text></comment></commentList></comments>
            """);
        parts["xl/externalLinks/externalLink1.xml"] = Text($"""<externalLink xmlns="{Main}"/>""");
        parts["xl/externalLinks/_rels/externalLink1.xml.rels"] = Text($"""
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{Office}/externalLinkPath" Target="/Users/LINKER/Grades.xlsx" TargetMode="External"/></Relationships>
            """);
        parts["_rels/.rels"] = Text($"""
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{Office}/officeDocument" Target="xl/workbook.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/><Relationship Id="rId3" Type="{Office}/extended-properties" Target="docProps/app.xml"/></Relationships>
            """);
        parts["xl/_rels/workbook.xml.rels"] = Text(Encoding.UTF8.GetString(parts["xl/_rels/workbook.xml.rels"])
            .Replace("</Relationships>", $"""<Relationship Id="rId9" Type="{Office}/externalLink" Target="externalLinks/externalLink1.xml"/></Relationships>""", StringComparison.Ordinal));
        foreach (string part in new[] { "drawings/drawing1.xml", "drawings/_rels/drawing1.xml.rels", "media/image1.png", "printerSettings/printerSettings1.bin" })
        {
            parts.Remove("xl/" + part);
        }

        parts["docProps/core.xml"] = Text("""
            <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>Form</dc:title><dc:creator>AUTHOR</dc:creator><cp:lastModifiedBy>EDITOR</cp:lastModifiedBy></cp:coreProperties>
            """);
        parts["docProps/app.xml"] = Text("""
            <Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties"><Application>Sheets</Application><Manager>MANAGER</Manager><Company>COMPANY</Company></Properties>
            """);
        change?.Invoke(parts);
    });

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);
}
