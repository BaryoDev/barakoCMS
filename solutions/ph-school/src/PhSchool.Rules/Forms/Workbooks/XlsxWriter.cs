using System.Globalization;
using System.Text;
using System.Xml;

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>Writes a drawn form as an .xlsx file. The same model gives the same bytes on the same runtime.</summary>
public static class XlsxWriter
{
    internal const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageLinks = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string PartType = "application/vnd.openxmlformats-officedocument.spreadsheetml.";

    public static byte[] Write(WorkbookModel workbook)
    {
        CheckSheets(workbook);
        XlsxStyles styles = new();
        List<byte[]> sheets = [];
        foreach (SheetModel sheet in workbook.Sheets)
        {
            sheets.Add(Xml(xml => new XlsxSheetWriter(xml, sheet, styles).Write()));
        }

        WorkbookPackage package = new();
        package.Add("[Content_Types].xml", Xml(xml => WriteContentTypes(xml, sheets.Count)));
        package.Add("_rels/.rels", Xml(WritePackageLinks));
        package.Add("xl/workbook.xml", Xml(xml => WriteWorkbook(xml, workbook)));
        package.Add("xl/_rels/workbook.xml.rels", Xml(xml => WriteWorkbookLinks(xml, sheets.Count)));
        package.Add("xl/styles.xml", Xml(styles.Write));
        for (int i = 0; i < sheets.Count; i++)
        {
            package.Add($"xl/worksheets/sheet{i + 1}.xml", sheets[i]);
        }

        return package.ToBytes();
    }

    internal static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    internal static string Text(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static void CheckSheets(WorkbookModel workbook)
    {
        if (workbook.Sheets.Count == 0)
        {
            throw new WorkbookException("A workbook needs a sheet.");
        }

        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (SheetModel sheet in workbook.Sheets)
        {
            if (SheetNames.Problem(sheet.Name) is string problem)
            {
                throw new WorkbookException(problem);
            }

            if (!names.Add(sheet.Name))
            {
                throw new WorkbookException($"Two sheets are named '{sheet.Name}'.");
            }
        }
    }

    private static byte[] Xml(Action<XmlWriter> write)
    {
        using MemoryStream stream = new();
        XmlWriterSettings settings = new() { Encoding = new UTF8Encoding(false), NewLineHandling = NewLineHandling.None };
        using (XmlWriter xml = XmlWriter.Create(stream, settings))
        {
            xml.WriteStartDocument(standalone: true);
            write(xml);
            xml.WriteEndDocument();
        }

        return stream.ToArray();
    }

    private static void WriteContentTypes(XmlWriter xml, int sheets)
    {
        void Override(string part, string type)
        {
            xml.WriteStartElement("Override", ContentTypes);
            xml.WriteAttributeString("PartName", part);
            xml.WriteAttributeString("ContentType", PartType + type);
            xml.WriteEndElement();
        }

        void Default(string extension, string type)
        {
            xml.WriteStartElement("Default", ContentTypes);
            xml.WriteAttributeString("Extension", extension);
            xml.WriteAttributeString("ContentType", type);
            xml.WriteEndElement();
        }

        xml.WriteStartElement("Types", ContentTypes);
        Default("rels", "application/vnd.openxmlformats-package.relationships+xml");
        Default("xml", "application/xml");
        Override("/xl/workbook.xml", "sheet.main+xml");
        Override("/xl/styles.xml", "styles+xml");
        for (int i = 1; i <= sheets; i++)
        {
            Override($"/xl/worksheets/sheet{i}.xml", "worksheet+xml");
        }

        xml.WriteEndElement();
    }

    private static void WritePackageLinks(XmlWriter xml)
    {
        xml.WriteStartElement("Relationships", PackageLinks);
        WriteLink(xml, "rId1", "officeDocument", "xl/workbook.xml");
        xml.WriteEndElement();
    }

    private static void WriteWorkbookLinks(XmlWriter xml, int sheets)
    {
        xml.WriteStartElement("Relationships", PackageLinks);
        for (int i = 1; i <= sheets; i++)
        {
            WriteLink(xml, $"rId{i}", "worksheet", $"worksheets/sheet{i}.xml");
        }

        WriteLink(xml, $"rId{sheets + 1}", "styles", "styles.xml");
        xml.WriteEndElement();
    }

    private static void WriteLink(XmlWriter xml, string id, string type, string target)
    {
        xml.WriteStartElement("Relationship", PackageLinks);
        xml.WriteAttributeString("Id", id);
        xml.WriteAttributeString("Type", $"{Office}/{type}");
        xml.WriteAttributeString("Target", target);
        xml.WriteEndElement();
    }

    private static void WriteWorkbook(XmlWriter xml, WorkbookModel workbook)
    {
        xml.WriteStartElement("workbook", Main);
        xml.WriteAttributeString("xmlns", "r", null, Office);
        xml.WriteStartElement("sheets", Main);
        for (int i = 0; i < workbook.Sheets.Count; i++)
        {
            xml.WriteStartElement("sheet", Main);
            xml.WriteAttributeString("name", workbook.Sheets[i].Name);
            xml.WriteAttributeString("sheetId", Text(i + 1));
            xml.WriteAttributeString("id", Office, $"rId{i + 1}");
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        xml.WriteEndElement();
    }
}
