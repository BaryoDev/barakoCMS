using System.Text;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>
/// Stands in for an official blank: a workbook with everything a real one tends to have, written by hand.
/// It is invented and copies no DepEd form.
/// </summary>
internal static class FakeOfficialBlank
{
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageLinks = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string PartType = "application/vnd.openxmlformats-officedocument.spreadsheetml.";

    public const string Sheet1 = $"""
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <worksheet xmlns="{Main}" xmlns:r="{Office}" xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006" mc:Ignorable="x14ac" xmlns:x14ac="http://schemas.microsoft.com/office/spreadsheetml/2009/9/ac"><sheetPr codeName="Blad1"><tabColor rgb="FF00B050"/><pageSetUpPr fitToPage="1"/></sheetPr><dimension ref="A1:F9"/><sheetViews><sheetView showGridLines="0" workbookViewId="0"><pane ySplit="4" topLeftCell="A5" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews><sheetFormatPr defaultRowHeight="15" x14ac:dyDescent="0.25"/><cols><col min="1" max="1" width="6.7109375" customWidth="1"/><col min="2" max="2" width="30.5" style="2" customWidth="1"/><col min="8" max="16384" width="0" hidden="1" customWidth="1"/></cols><sheetData>
          <row r="1" spans="1:6" ht="30" customHeight="1" x14ac:dyDescent="0.25"><c r="A1" s="1" t="s"><v>0</v></c><c r="B1" s="1"/></row>
          <row r="3" spans="1:6"><c r="A3" t="s"><v>1</v></c><c r="B3" s="2"/><c r="C3" s="2"/><c r="D3" s="2"/><c r="F3" s="3"/></row>
          <row r="5" s="3" customFormat="1"><c r="A5"><v>1</v></c><c r="C5"><v>10</v></c><c r="E5" s="2"><f t="shared" ref="E5:E6" si="0">C5*2</f><v>20</v></c></row>
          <row r="6"><c r="A6"><v>2</v></c><c r="C6"><v>4</v></c><c r="E6" s="2"><f t="shared" si="0"/><v>8</v></c></row>
          <row r="9"><c r="C9" s="2"><f>SUM(C5:C6)</f><v>14</v></c><c r="D9"><f t="array" ref="D9:E9">C5:C6*1</f><v>10</v></c><c r="E9"><v>4</v></c></row>
        </sheetData><sheetProtection sheet="1" objects="1"/><mergeCells count="2"><mergeCell ref="A1:F1"/><mergeCell ref="B3:D3"/></mergeCells><conditionalFormatting sqref="C5:C6"><cfRule type="cellIs" dxfId="0" priority="1" operator="lessThan"><formula>5</formula></cfRule></conditionalFormatting><dataValidations count="1"><dataValidation type="list" sqref="F3"><formula1>"M,F"</formula1></dataValidation></dataValidations><printOptions horizontalCentered="1"/><pageMargins left="0.25" right="0.25" top="0.5" bottom="0.5" header="0.3" footer="0.3"/><pageSetup paperSize="14" orientation="landscape" r:id="rId2"/><headerFooter><oddFooter>&amp;LInvented blank&amp;RPage &amp;P of &amp;N</oddFooter></headerFooter><rowBreaks count="1" manualBreakCount="1"><brk id="9" max="16383" man="1"/></rowBreaks><drawing r:id="rId1"/></worksheet>
        """;

    private const string Sheet2 = $"""
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <worksheet xmlns="{Main}"><sheetData><row><c><v>1</v></c><c><v>2</v></c></row><row/><row><c t="s"><v>2</v></c></row></sheetData></worksheet>
        """;

    private const string Workbook = $"""
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <workbook xmlns="{Main}" xmlns:r="{Office}"><workbookPr defaultThemeVersion="124226"/><bookViews><workbookView activeTab="0"/></bookViews><sheets><sheet name="Form 1" sheetId="4" r:id="rId1"/><sheet name="Back" sheetId="7" r:id="rId2"/></sheets><definedNames><definedName name="_xlnm.Print_Area" localSheetId="0">'Form 1'!$A$1:$F$9</definedName><definedName name="Adviser" localSheetId="0">'Form 1'!$F$3</definedName><definedName name="Adviser" localSheetId="1">Back!$B$1</definedName><definedName name="Block">'Form 1'!$A$5:$C$6</definedName><definedName name="Rate">0.5</definedName><definedName name="SchoolName">'Form 1'!$B$3:$D$3</definedName></definedNames><calcPr calcId="145621"/></workbook>
        """;

    private const string Strings = $"""
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <sst xmlns="{Main}" count="3" uniqueCount="3"><si><t>INVENTED FORM</t></si><si><r><rPr><b/></rPr><t>School </t></r><r><t>name</t></r></si><si><t>Remarks</t></si></sst>
        """;

    private const string Styles = $"""
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <styleSheet xmlns="{Main}"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="16"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="2"><border><left/><right/><top/><bottom/></border><border><left style="thin"/><right style="thin"/><top style="thin"/><bottom style="thin"/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="4"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/><xf numFmtId="0" fontId="0" fillId="0" borderId="1" xfId="0" applyBorder="1"/><xf numFmtId="0" fontId="1" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1"/></cellXfs><dxfs count="1"><dxf><font><color rgb="FFFF0000"/></font></dxf></dxfs></styleSheet>
        """;

    private const string Drawing = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <xdr:wsDr xmlns:xdr="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><xdr:oneCellAnchor><xdr:from><xdr:col>0</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>0</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from><xdr:ext cx="300000" cy="300000"/><xdr:pic><xdr:nvPicPr><xdr:cNvPr id="2" name="Seal"/><xdr:cNvPicPr/></xdr:nvPicPr><xdr:blipFill><a:blip xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" r:embed="rId1"/><a:stretch><a:fillRect/></a:stretch></xdr:blipFill><xdr:spPr><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></xdr:spPr></xdr:pic><xdr:clientData/></xdr:oneCellAnchor></xdr:wsDr>
        """;

    // A picture of one grey dot.
    private const string Picture =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    public static byte[] Build(Action<Dictionary<string, byte[]>>? change = null)
    {
        Dictionary<string, byte[]> parts = new()
        {
            ["[Content_Types].xml"] = Text($"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="bin" ContentType="{PartType}printerSettings"/><Default Extension="png" ContentType="image/png"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="{PartType}sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="{PartType}worksheet+xml"/><Override PartName="/xl/worksheets/sheet2.xml" ContentType="{PartType}worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="{PartType}styles+xml"/><Override PartName="/xl/sharedStrings.xml" ContentType="{PartType}sharedStrings+xml"/><Override PartName="/xl/drawings/drawing1.xml" ContentType="application/vnd.openxmlformats-officedocument.drawing+xml"/><Override PartName="/xl/calcChain.xml" ContentType="{PartType}calcChain+xml"/></Types>
                """),
            ["_rels/.rels"] = Links(("rId1", "officeDocument", "xl/workbook.xml")),
            ["xl/workbook.xml"] = Text(Workbook),
            ["xl/_rels/workbook.xml.rels"] = Links(
                ("rId1", "worksheet", "worksheets/sheet1.xml"),
                ("rId2", "worksheet", "/xl/worksheets/sheet2.xml"),
                ("rId3", "styles", "styles.xml"),
                ("rId4", "sharedStrings", "sharedStrings.xml"),
                ("rId5", "calcChain", "calcChain.xml")),
            ["xl/worksheets/sheet1.xml"] = Text(Sheet1),
            ["xl/worksheets/_rels/sheet1.xml.rels"] = Links(
                ("rId1", "drawing", "../drawings/drawing1.xml"),
                ("rId2", "printerSettings", "../printerSettings/printerSettings1.bin")),
            ["xl/worksheets/sheet2.xml"] = Text(Sheet2),
            ["xl/styles.xml"] = Text(Styles),
            ["xl/sharedStrings.xml"] = Text(Strings),
            ["xl/drawings/drawing1.xml"] = Text(Drawing),
            ["xl/drawings/_rels/drawing1.xml.rels"] = Links(("rId1", "image", "../media/image1.png")),
            ["xl/media/image1.png"] = Convert.FromBase64String(Picture),
            ["xl/printerSettings/printerSettings1.bin"] = [1, 0, 2, 0, 255],
            ["xl/calcChain.xml"] = Text($"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <calcChain xmlns="{Main}"><c r="C9" i="4"/><c r="D9" i="4" a="1"/><c r="E5" i="4"/><c r="E6" i="4"/></calcChain>
                """),
        };
        change?.Invoke(parts);
        return WorkbookFiles.Zip(parts);
    }

    public static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] Links(params (string Id, string Type, string Target)[] links) => Text(
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="{PackageLinks}">"""
        + string.Concat(links.Select(link => $"""<Relationship Id="{link.Id}" Type="{Office}/{link.Type}" Target="{link.Target}"/>"""))
        + "</Relationships>");
}
