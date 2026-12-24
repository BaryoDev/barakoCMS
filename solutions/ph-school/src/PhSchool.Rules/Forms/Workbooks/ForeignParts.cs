using System.Xml.Linq;

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>
/// Refuses a file with a part of another kind than the official blanks have, such as a macro, an embedded
/// program or a link to another file. The list says what may be there, so a kind nobody thought of is refused too.
/// </summary>
internal static class ForeignParts
{
    private static readonly string[] OfEveryFile =
        ["officeDocument", "core-properties", "extended-properties", "custom-properties", "theme", "styles", "image", "hyperlink"];

    public static IReadOnlyList<string> OfWorkbooks { get; } =
    [
        .. OfEveryFile, "worksheet", "sharedStrings", "calcChain", "printerSettings", "drawing", "vmlDrawing", "ctrlProp", "comments", "sheetMetadata",
        "FeaturePropertyBag", "rdRichValue", "rdRichValueStructure", "rdRichValueTypes", "externalLink", "externalLinkPath",
    ];

    public static IReadOnlyList<string> OfDocuments { get; } =
        [.. OfEveryFile, "settings", "webSettings", "fontTable", "numbering", "header", "footer"];

    /// <param name="package">The file.</param>
    /// <param name="allowed">The last word of each type of relationship that may be there.</param>
    /// <param name="reviewed">Links to other files somebody looked at. Even one of these may not hold values or start a program.</param>
    public static void Refuse(WorkbookPackage package, IReadOnlyList<string> allowed, IReadOnlyList<string> reviewed)
    {
        HashSet<string> reached = new(StringComparer.OrdinalIgnoreCase) { "[Content_Types].xml" };
        foreach (string links in package.Names.Where(IsLinks))
        {
            foreach (XElement link in WorkbookMap.Relationships(package.ReadXml(links)))
            {
                string kind = ((string?)link.Attribute("Type") ?? "").Split('/')[^1];
                bool outside = WorkbookMap.IsExternal(link);
                Require(allowed.Contains(kind) && (!outside || kind is "hyperlink" or "externalLinkPath"));
                if (!outside)
                {
                    reached.Add(WorkbookMap.Resolve(SourceOf(links), (string?)link.Attribute("Target")));
                }

                if (kind == "externalLink")
                {
                    string part = WorkbookMap.Resolve(SourceOf(links), (string?)link.Attribute("Target"));
                    Require(reviewed.Contains(part) && IsEmptyLink(package.ReadXml(part)));
                }
            }
        }

        // A part nothing points to does no harm in Excel, and has no business in a blank.
        Require(package.Names.All(name => IsLinks(name) || name.EndsWith('/') || reached.Contains(name)));
    }

    private static bool IsEmptyLink(XDocument link) =>
        !link.Descendants().Any(element => element.Name.LocalName is "ddeLink" or "oleLink" or "v");

    private static bool IsLinks(string name) => name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase);

    /// <summary>The part that <c>xl/_rels/workbook.xml.rels</c> belongs to.</summary>
    private static string SourceOf(string links) =>
        links.Replace("_rels/", "", StringComparison.OrdinalIgnoreCase)[..^".rels".Length];

    private static void Require(bool ok)
    {
        if (!ok)
        {
            throw new WorkbookException("The file has a part the official blank does not have, such as a macro, an embedded file or a link to another file.");
        }
    }
}
