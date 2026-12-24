#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Xml.Linq;

namespace PhSchool.Rules.Forms.Workbooks;

/// <param name="Position">Counted from 1, over every sheet of the workbook.</param>
internal sealed record SheetEntry(string Name, string Part, bool IsHidden, int Position)
{
    /// <summary>What to call the sheet in a message. People name helper sheets after themselves, so a hidden one goes by position.</summary>
    public string Label => IsHidden ? $"#{Position}" : Name;
}

/// <summary>A name for cells. <c>Sheet</c> is null when the name is for the whole workbook.</summary>
internal sealed record DefinedName(string Name, string? Sheet, string RefersTo);

/// <summary>Finds the sheets and names of a workbook. Elements are matched by local name, since strict files use another namespace.</summary>
internal sealed class WorkbookMap
{
    private readonly List<string> _all = [];

    public WorkbookMap(WorkbookPackage package)
    {
        XDocument root = package.ReadXml("_rels/.rels");
        XElement office = Relationships(root).FirstOrDefault(link => IsType(link, "/officeDocument") && !IsExternal(link))
            ?? throw new WorkbookException("The file has no workbook in it.");
        WorkbookPart = Resolve("", (string?)office.Attribute("Target"));
        WorkbookRelationships = RelationshipsOf(WorkbookPart);
        Workbook = package.ReadXml(WorkbookPart);
        XDocument links = package.ReadXml(WorkbookRelationships);

        Dictionary<string, XElement> byId = new(StringComparer.Ordinal);
        foreach (XElement link in Relationships(links))
        {
            byId[(string?)link.Attribute("Id") ?? ""] = link;
        }

        HashSet<string> parts = new(StringComparer.OrdinalIgnoreCase);
        foreach (XElement sheet in Child(Workbook.Root, "sheets").Elements())
        {
            string name = (string?)sheet.Attribute("name") ?? "";
            string id = sheet.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.NamespaceName.Length > 0)?.Value ?? "";
            if (!byId.TryGetValue(id, out XElement? link) || IsExternal(link))
            {
                throw new WorkbookException($"Sheet '{name}' is not in the file.");
            }

            _all.Add(name);
            if (IsType(link, "/worksheet"))
            {
                string part = Resolve(WorkbookPart, (string?)link.Attribute("Target"));
                if (!parts.Add(part))
                {
                    throw new WorkbookException($"Sheet '{name}' is kept in the same part as another sheet.");
                }

                Sheets.Add(new SheetEntry(name, part, (string?)sheet.Attribute("state") is "hidden" or "veryHidden", _all.Count));
            }
        }

        XElement? strings = Relationships(links).FirstOrDefault(link => IsType(link, "/sharedStrings") && !IsExternal(link));
        SharedStringsPart = strings is null ? null : Resolve(WorkbookPart, (string?)strings.Attribute("Target"));
        XElement? chain = Relationships(links).FirstOrDefault(link => IsType(link, "/calcChain") && !IsExternal(link));
        CalcChainPart = chain is null ? null : Resolve(WorkbookPart, (string?)chain.Attribute("Target"));
        Names = [.. ReadNames()];
    }

    public string WorkbookPart { get; }

    public string WorkbookRelationships { get; }

    public XDocument Workbook { get; }

    public List<SheetEntry> Sheets { get; } = [];

    public string? SharedStringsPart { get; }

    public string? CalcChainPart { get; }

    public IReadOnlyList<DefinedName> Names { get; }

    /// <param name="reference">A sheet name, or <c>#2</c> for the second sheet, which then has to be a hidden one.</param>
    public SheetEntry Find(string reference) =>
        Sheets.FirstOrDefault(sheet => string.Equals(sheet.Name, reference, StringComparison.OrdinalIgnoreCase) || (sheet.IsHidden && sheet.Label == reference))
        ?? throw new WorkbookException($"The workbook has no sheet '{reference}'.");

    public static IEnumerable<XElement> Relationships(XDocument document) =>
        document.Root?.Elements().Where(element => element.Name.LocalName == "Relationship") ?? [];

    public static bool IsType(XElement relationship, string ending) =>
        ((string?)relationship.Attribute("Type") ?? "").EndsWith(ending, StringComparison.Ordinal);

    public static IEnumerable<XElement> Children(XElement? parent, string name) =>
        parent?.Elements().Where(element => element.Name.LocalName == name) ?? [];

    /// <summary>The path of a part a relationship points to, which may be relative to the part that holds it.</summary>
    public static string Resolve(string from, string? target)
    {
        List<string> steps = [];
        if (target?.StartsWith('/') != true)
        {
            steps.AddRange(from.Split('/')[..^1]);
        }

        foreach (string step in (target ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (step == ".." && steps.Count == 0)
            {
                throw new WorkbookException("The workbook points to a part outside itself.");
            }

            if (step == "..")
            {
                steps.RemoveAt(steps.Count - 1);
            }
            else if (step != ".")
            {
                steps.Add(step);
            }
        }

        return string.Join('/', steps);
    }

    private static XElement Child(XElement? parent, string name) =>
        Children(parent, name).FirstOrDefault() ?? throw new WorkbookException($"The workbook has no '{name}'.");

    private static bool IsExternal(XElement relationship) =>
        string.Equals((string?)relationship.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase);

    public static string RelationshipsOf(string part)
    {
        int slash = part.LastIndexOf('/') + 1;
        return $"{part[..slash]}_rels/{part[slash..]}.rels";
    }

    private IEnumerable<DefinedName> ReadNames()
    {
        XElement? names = Children(Workbook.Root, "definedNames").FirstOrDefault();
        foreach (XElement name in Children(names, "definedName"))
        {
            string? sheet = int.TryParse((string?)name.Attribute("localSheetId"), out int index) && index >= 0 && index < _all.Count
                ? _all[index]
                : null;
            yield return new DefinedName((string?)name.Attribute("name") ?? "", sheet, name.Value);
        }
    }
}
