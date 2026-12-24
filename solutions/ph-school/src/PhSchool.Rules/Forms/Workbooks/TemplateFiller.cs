using System.Xml.Linq;

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>A value for one cell of a template, found by address or by the name the workbook gives it.</summary>
public sealed record CellFill
{
    private CellFill(string? sheet, CellAddress? address, string? name, CellContent content) =>
        (Sheet, Address, Name, Content) = (sheet, address, name, content);

    public string? Sheet { get; }

    public CellAddress? Address { get; }

    public string? Name { get; }

    public CellContent Content { get; }

    public static CellFill At(string sheet, string address, CellContent content) => At(sheet, CellAddress.Parse(address), content);

    public static CellFill At(string sheet, CellAddress address, CellContent content) => new(sheet, address, null, content);

    /// <param name="name">A defined name for one cell or one merged range.</param>
    /// <param name="content">The value. Empty clears the cell and keeps its style.</param>
    /// <param name="sheet">Needed only when several sheets define the same name.</param>
    public static CellFill Named(string name, CellContent content, string? sheet = null) => new(sheet, null, name, content);

    /// <summary>
    /// The bound cells of one page of a drawn form, for an official blank laid out the same way. The blank
    /// holds one page, so a form of three pages fills three copies of it.
    /// </summary>
    public static IReadOnlyList<CellFill> FromPage(DrawnForm form, int page) =>
        [.. form.BoundCells.Where(cell => cell.Page == page).Select(cell => At(cell.Sheet, cell.At, cell.Content))];
}

public enum FormulaCells
{
    /// <summary>Filling a cell that holds a formula is an error.</summary>
    Refuse,

    /// <summary>The formula stays and the value is not written. The result lists the cell.</summary>
    Keep,

    /// <summary>The value takes the place of the formula. The result lists the cell.</summary>
    Replace,
}

public sealed record RowsToMerge(string Sheet, CellRange Range);

public sealed record FillOptions
{
    public static FillOptions Default { get; } = new();

    public FormulaCells Formulas { get; init; } = FormulaCells.Refuse;

    /// <summary>
    /// Takes the stored result out of every formula, on every sheet. Excel recalculates a filled workbook when
    /// it opens it, but LibreOffice trusts a stored result and would show and print the totals of the empty
    /// blank. Turned off, only the sheets that are filled change.
    /// </summary>
    public bool ClearFormulaResults { get; init; } = true;

    /// <summary>Values to take out before anything is filled, for a template somebody left data in.</summary>
    public IReadOnlyList<CellsToClear> Clear { get; init; } = [];

    /// <summary>Ranges in which each row becomes one merged cell, for a template that splits a cell too narrow to fill.</summary>
    public IReadOnlyList<RowsToMerge> Merge { get; init; } = [];

    /// <summary>Takes out the author, last editor, company, folders and comment authors that the template names.</summary>
    public bool StripPersonalProperties { get; init; }

    public WorkbookLimits Limits { get; init; } = WorkbookLimits.Default;
}

/// <param name="File">The filled workbook.</param>
/// <param name="Merged">The rows of <see cref="FillOptions.Merge"/> that were not one cell in the template.</param>
/// <param name="FormulasMet">Cells that held a formula which was kept or replaced, as <c>Sheet!B7</c>.</param>
public sealed record FilledTemplate(byte[] File, IReadOnlyList<string> FormulasMet, IReadOnlyList<RowsToMerge> Merged);

/// <summary>
/// Puts values into an existing workbook. Every part it does not have to touch comes out byte for byte, and
/// in a sheet it touches only the cells it was given change, apart from the stored results of formulas.
/// </summary>
public static class TemplateFiller
{
    // calcPr comes after these in a workbook, so a new one goes behind the last of them that is there.
    private static readonly string[] BeforeCalculation =
        ["sheets", "functionGroups", "externalReferences", "definedNames"];

    public static FilledTemplate Fill(byte[] template, IReadOnlyList<CellFill> fills, FillOptions? options = null)
    {
        options ??= FillOptions.Default;
        WorkbookPackage package = WorkbookPackage.Open(template, options.Limits);
        WorkbookMap map = new(package);
        Dictionary<string, TemplateSheet> sheets = new(StringComparer.OrdinalIgnoreCase);
        HashSet<(string Part, CellAddress At)> filled = [];
        List<string> met = [];
        TemplateSheet Open(SheetEntry entry)
        {
            if (!sheets.TryGetValue(entry.Part, out TemplateSheet? sheet))
            {
                sheet = new TemplateSheet(entry.Label, package.ReadXml(entry.Part));
                sheets.Add(entry.Part, sheet);
            }

            return sheet;
        }

        if (options.Clear.Count > 0)
        {
            TemplateCleaner.Clear(package, map, options.Clear, Open);
        }

        List<RowsToMerge> merged = [.. options.Merge.SelectMany(rows =>
            Open(map.Find(rows.Sheet)).MergeRows(rows.Range).Select(range => new RowsToMerge(rows.Sheet, range)))];

        foreach (CellFill fill in fills)
        {
            (SheetEntry entry, CellRange target) = Locate(map, fill);
            TemplateSheet sheet = Open(entry);
            CellAddress at = sheet.SingleCell(target)
                ?? throw new WorkbookException($"The name '{fill.Name}' stands for {target}, which is more than one cell.");
            if (!filled.Add((entry.Part, at)))
            {
                throw new WorkbookException($"{entry.Name}!{at} is filled twice.");
            }

            if (sheet.Set(at, fill.Content, options.Formulas))
            {
                met.Add($"{entry.Name}!{at}");
            }
        }

        bool mayHaveFormulas = !options.ClearFormulaResults || ClearFormulaResults(package, map, sheets);

        foreach ((string part, TemplateSheet sheet) in sheets)
        {
            package.ReplaceXml(part, sheet.Document);
        }

        if (met.Count > 0 && options.Formulas == FormulaCells.Replace)
        {
            DropCalculationChain(package, map);
        }

        if (mayHaveFormulas)
        {
            AskForRecalculation(package, map);
        }

        if (options.StripPersonalProperties)
        {
            TemplateCleaner.StripPersonalProperties(package, map);
        }

        return new FilledTemplate(package.ToBytes(), met, merged);
    }

    /// <summary>True when any sheet has a formula.</summary>
    private static bool ClearFormulaResults(WorkbookPackage package, WorkbookMap map, Dictionary<string, TemplateSheet> sheets)
    {
        bool any = false;
        foreach (SheetEntry entry in map.Sheets)
        {
            bool open = sheets.TryGetValue(entry.Part, out TemplateSheet? sheet);
            sheet ??= new TemplateSheet(entry.Label, package.ReadXml(entry.Part));
            bool hasFormulas = sheet.ClearFormulaResults();
            any |= hasFormulas;
            if (hasFormulas && !open)
            {
                sheets.Add(entry.Part, sheet);
            }
        }

        return any;
    }

    private static (SheetEntry Sheet, CellRange Target) Locate(WorkbookMap map, CellFill fill)
    {
        if (fill.Address is CellAddress address)
        {
            return (SheetNamed(map, fill.Sheet!), new CellRange(address, address));
        }

        List<DefinedName> names = [.. map.Names.Where(name =>
            string.Equals(name.Name, fill.Name, StringComparison.OrdinalIgnoreCase)
            && (fill.Sheet is null || string.Equals(name.Sheet, fill.Sheet, StringComparison.OrdinalIgnoreCase)))];
        DefinedName? found = names.Count == 1 ? names[0] : names.SingleOrDefault(name => name.Sheet is null);
        if (found is null)
        {
            throw new WorkbookException(names.Count == 0
                ? $"The workbook has no name '{fill.Name}'."
                : $"Several sheets define the name '{fill.Name}'. Say which sheet.");
        }

        if (!SheetReference.TryParse(found.RefersTo, out (string? Sheet, CellRange Range) target) || target.Sheet is null)
        {
            throw new WorkbookException($"The name '{fill.Name}' does not stand for a cell.");
        }

        return (SheetNamed(map, target.Sheet), target.Range);
    }

    private static SheetEntry SheetNamed(WorkbookMap map, string name) =>
        map.Find(name);

    /// <summary>The chain lists every formula cell. One that is out of date makes Excel report a damaged file.</summary>
    private static void DropCalculationChain(WorkbookPackage package, WorkbookMap map)
    {
        if (map.CalcChainPart is not string chain)
        {
            return;
        }

        package.Remove(chain);
        XDocument links = package.ReadXml(map.WorkbookRelationships);
        WorkbookMap.Relationships(links).Where(link => WorkbookMap.IsType(link, "/calcChain")).ToList().ForEach(link => link.Remove());
        package.ReplaceXml(map.WorkbookRelationships, links);

        const string typesPart = "[Content_Types].xml";
        XDocument types = package.ReadXml(typesPart);
        WorkbookMap.Children(types.Root, "Override")
            .Where(type => string.Equals((string?)type.Attribute("PartName"), "/" + chain, StringComparison.OrdinalIgnoreCase))
            .ToList()
            .ForEach(type => type.Remove());
        package.ReplaceXml(typesPart, types);
    }

    private static void AskForRecalculation(WorkbookPackage package, WorkbookMap map)
    {
        XElement root = map.Workbook.Root!;
        XElement? settings = WorkbookMap.Children(root, "calcPr").FirstOrDefault();
        if (settings is null)
        {
            settings = new XElement(root.Name.Namespace + "calcPr");
            root.Elements().Last(element => BeforeCalculation.Contains(element.Name.LocalName)).AddAfterSelf(settings);
        }

        settings.SetAttributeValue("fullCalcOnLoad", "1");
        package.ReplaceXml(map.WorkbookPart, map.Workbook);
    }
}
