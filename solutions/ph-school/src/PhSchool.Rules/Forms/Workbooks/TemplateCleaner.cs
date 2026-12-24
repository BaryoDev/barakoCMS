#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Xml.Linq;

namespace PhSchool.Rules.Forms.Workbooks;

/// <param name="Sheet">A sheet name, or <c>#2</c> for the second sheet, since the name itself may be a person's.</param>
public sealed record CellsToClear(string Sheet, CellRange Range);

/// <summary>Takes out of a workbook what somebody left in it.</summary>
internal static class TemplateCleaner
{
    private const int MostAuthors = 50;

    /// <summary>
    /// Empties the values and links in the ranges, and the text they pointed to: an emptied cell alone would leave its
    /// text in the shared table of the file. Formulas stay, for the caller to refuse.
    /// </summary>
    public static void Clear(WorkbookPackage package, WorkbookMap map, IReadOnlyList<CellsToClear> ranges, Func<SheetEntry, TemplateSheet> open)
    {
        HashSet<int> removed = [];
        foreach (CellsToClear cells in ranges)
        {
            SheetEntry entry = map.Find(cells.Sheet);
            TemplateSheet sheet = open(entry);
            removed.UnionWith(sheet.ClearValues(cells.Range));
            RemoveTargets(package, WorkbookMap.RelationshipsOf(entry.Part), sheet.RemoveLinks(cells.Range));
        }

        if (removed.Count == 0 || map.SharedStringsPart is not string part)
        {
            return;
        }

        foreach (SheetEntry entry in map.Sheets)
        {
            removed.ExceptWith(open(entry).SharedTexts());
        }

        XDocument strings = package.ReadXml(part);
        XElement[] texts = [.. WorkbookMap.Children(strings.Root, "si")];
        foreach (int index in removed.Where(index => index < texts.Length))
        {
            XNamespace ns = texts[index].Name.Namespace;
            texts[index].ReplaceNodes(new XElement(ns + "t"));
        }

        package.ReplaceXml(part, strings);
    }

    private static void RemoveTargets(WorkbookPackage package, string part, IReadOnlySet<string> ids)
    {
        if (ids.Count == 0 || !package.Has(part))
        {
            return;
        }

        XDocument links = package.ReadXml(part);
        XElement[] kept = [.. WorkbookMap.Relationships(links).Where(link => !ids.Contains((string?)link.Attribute("Id") ?? ""))];
        links.Root!.ReplaceNodes(kept);
        package.ReplaceXml(part, links);
    }

    /// <summary>Takes out who made the file, for which company and in which folder, and who wrote its comments.</summary>
    public static void StripPersonalProperties(WorkbookPackage package, WorkbookMap map)
    {
        EmptyProperties(package);
        // The path sits in a pair of wrappers that mean nothing without it.
        XElement[] around = [.. map.Workbook.Root!.Elements().Where(outer => outer.DescendantsAndSelf().Any(element => element.Name.LocalName == "absPath"))];
        if (around.Length > 0)
        {
            map.Workbook.Root.ReplaceNodes(map.Workbook.Root.Nodes().Except(around).ToArray());
            package.ReplaceXml(map.WorkbookPart, map.Workbook);
        }

        foreach (string part in LinksToOtherWorkbooks(package).ToList())
        {
            XDocument links = package.ReadXml(part);
            foreach (XAttribute target in Folders(links).ToList())
            {
                target.Value = "workbook.xlsx";
            }

            package.ReplaceXml(part, links);
        }

        foreach (string part in map.Sheets.SelectMany(sheet => CommentParts(package, sheet)).Distinct())
        {
            StripAuthors(package, part);
        }
    }

    /// <summary>The part of it that is the same in a Word file.</summary>
    public static void EmptyProperties(WorkbookPackage package)
    {
        foreach (string part in PropertyParts(package))
        {
            XDocument document = package.ReadXml(part);
            XElement[] personal = [.. PersonalProperties(document)];
            if (personal.Length > 0)
            {
                document.Root!.ReplaceNodes(document.Root.Nodes().Except(personal).ToArray());
                package.ReplaceXml(part, document);
            }
        }
    }

    /// <summary>
    /// Every property a person can type in or that repeats what a person typed. The list is of the few that stay, so a
    /// field nobody thought of goes too. The title goes with them, since a title is free text.
    /// </summary>
    public static IEnumerable<XElement> PersonalProperties(XDocument document) => document.Root?.Elements()
        .Where(element => !PropertiesThatStay.Contains(element.Name.LocalName)) ?? [];

    private static readonly HashSet<string> PropertiesThatStay =
    [
        "created", "modified", "lastPrinted", "revision", "Application", "AppVersion", "DocSecurity", "ScaleCrop", "LinksUpToDate",
        "SharedDoc", "HyperlinksChanged", "TotalTime", "Pages", "Words", "Characters", "Lines", "Paragraphs", "CharactersWithSpaces",
    ];

    /// <summary>Excel keeps them in docProps, another program may not.</summary>
    public static IReadOnlyList<string> PropertyParts(WorkbookPackage package) =>
    [
        .. (package.Has("_rels/.rels") ? WorkbookMap.Relationships(package.ReadXml("_rels/.rels")) : [])
            .Where(link => WorkbookMap.IsType(link, "/core-properties") || WorkbookMap.IsType(link, "/extended-properties") || WorkbookMap.IsType(link, "/custom-properties"))
            .Select(link => WorkbookMap.Resolve("", (string?)link.Attribute("Target")))
            .Concat(["docProps/core.xml", "docProps/app.xml", "docProps/custom.xml"])
            .Where(package.Has)
            .Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    /// <summary>The parts that say in which folder a linked workbook was, which tends to hold a user name.</summary>
    public static IEnumerable<string> LinksToOtherWorkbooks(WorkbookPackage package) => package.Names
        .Where(name => name.Contains("externalLinks/_rels/", StringComparison.OrdinalIgnoreCase) && Folders(package.ReadXml(name)).Any());

    private static IEnumerable<XAttribute> Folders(XDocument links) => WorkbookMap.Relationships(links)
        .Select(link => link.Attribute("Target"))
        .OfType<XAttribute>()
        .Where(target => target.Value.AsSpan().ContainsAny('/', '\\'));

    public static IEnumerable<string> CommentParts(WorkbookPackage package, SheetEntry sheet)
    {
        string links = WorkbookMap.RelationshipsOf(sheet.Part);
        return package.Has(links)
            ? [.. WorkbookMap.Relationships(package.ReadXml(links))
                .Where(link => WorkbookMap.IsType(link, "/comments"))
                .Select(link => WorkbookMap.Resolve(sheet.Part, (string?)link.Attribute("Target")))]
            : [];
    }

    /// <summary>Excel also starts the text of a comment with the name of its author.</summary>
    private static void StripAuthors(WorkbookPackage package, string part)
    {
        XDocument comments = package.ReadXml(part);
        XElement[] authors = [.. comments.Descendants().Where(element => element.Name.LocalName == "author" && element.Value.Trim().Length > 0)];
        if (authors.Length > MostAuthors)
        {
            throw new WorkbookException("The file has comments by more people than the limit.");
        }

        foreach (XElement author in authors)
        {
            string name = author.Value.Trim();
            foreach (XElement text in comments.Descendants().Where(element => element.Name.LocalName == "t"))
            {
                text.Value = text.Value.Replace(name, "", StringComparison.OrdinalIgnoreCase);
            }

            author.Value = "";
        }

        if (authors.Length > 0)
        {
            package.ReplaceXml(part, comments);
        }
    }
}
