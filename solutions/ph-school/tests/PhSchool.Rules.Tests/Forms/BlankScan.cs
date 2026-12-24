#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Tests.Forms;

public enum FindingKind
{
    TextOnHiddenSheet,
    NumberOnHiddenSheet,

    /// <summary>A number or date on a sheet people see. A blank form has few reasons to hold one.</summary>
    Number,

    /// <summary>Text with an e-mail address or a long number in it.</summary>
    AddressOrLongNumber,
    InHiddenRowOrColumn,
    OutsidePrintArea,

    /// <summary>A note on a cell.</summary>
    Comment,

    /// <summary>A link that leads out of the file, such as an e-mail address.</summary>
    Link,

    /// <summary>A name or company in the properties of the file, or the name of who wrote a comment.</summary>
    PersonalProperty,

    /// <summary>The folder the file or a workbook it links to was saved in, which tends to hold a user name.</summary>
    SavedPath,

    /// <summary>Text no cell uses, which stays in a file after its cell is emptied.</summary>
    UnusedText,

    /// <summary>A result a formula had when the file was saved on a sheet that is hidden.</summary>
    SavedResultOnHiddenSheet,

    /// <summary>A part that may hold a copy of data: values of another workbook, a picture of the first page, and so on.</summary>
    Part,
}

/// <param name="Sheet">Null when the finding is about the file and not about a cell. A hidden sheet goes by position, such as <c>#2</c>.</param>
/// <param name="Place">A range, or the name of a part or property. Never what is in it.</param>
public sealed record BlankFinding(FindingKind Kind, string? Sheet, string Place)
{
    public override string ToString() => Sheet is null ? $"{Kind} {Place}" : $"{Kind} {Sheet}!{Place}";
}

/// <summary>
/// Looks through a blank for what somebody may have left in it. It says where and what kind, never the value,
/// so its result can be shown. It is what to run on a file before its sum is added to a map.
/// </summary>
public static partial class BlankScan
{
    private const double SmallestRowPoints = 4;
    private const double SmallestColumnCharacters = 0.5;
    private const int MostPrintAreas = 1_000;

    private static readonly string[] PartsWithCopies =
        ["externalLinks/externalLink", "thumbnail", "persons/", "threadedComments/", "pivotCache/", "revisions/", "queryTables/", "connections.xml", "docProps/custom.xml", "customXml/item", "embeddings/"];

    public static IReadOnlyList<BlankFinding> Read(byte[] file, WorkbookLimits? limits = null)
    {
        WorkbookPackage package = WorkbookPackage.Open(file, limits ?? WorkbookLimits.Default);
        WorkbookMap map = new(package);
        List<BlankFinding> found = [];
        IReadOnlyList<string> strings = map.SharedStringsPart is string part
            ? [.. WorkbookMap.Children(package.ReadXml(part).Root, "si").Select(SheetReader.RichText)]
            : [];
        bool[] used = new bool[strings.Count];
        foreach (SheetEntry sheet in map.Sheets)
        {
            XDocument document = package.ReadXml(sheet.Part);
            MarkUsed(document, used);
            ReadCells(map, sheet, document, strings, found);
            ReadLinks(package, sheet, found);
        }

        found.AddRange(used.Select((isUsed, index) => (isUsed, index))
            .Where(text => !text.isUsed && strings[text.index].Length > 0)
            .Select(text => new BlankFinding(FindingKind.UnusedText, null, $"shared text {text.index}")));
        ReadProperties(package, map, found);
        return found;
    }

    /// <summary>What it finds in a file that the map does not list as reviewed. The cells the map clears have to be empty already.</summary>
    public static IReadOnlyList<BlankFinding> NotReviewed(BlankMap map, byte[] cleared) => [.. Read(cleared).Where(finding => !IsReviewed(map, finding))];

    private static bool IsReviewed(BlankMap map, BlankFinding finding)
    {
        if (finding.Sheet is null || !CellRange.TryParse(finding.Place, out CellRange cells))
        {
            return map.Reviewed.Any(reviewed => reviewed.Sheet == finding.Sheet && reviewed.Place == finding.Place);
        }

        List<CellRange> known = [.. map.Reviewed
            .Where(reviewed => reviewed.Sheet == finding.Sheet)
            .SelectMany(reviewed => reviewed.Place.Split(' '))
            .Where(place => CellRange.TryParse(place, out _))
            .Select(CellRange.Parse)];
        return cells.Cells().All(cell => known.Any(range => range.Contains(cell)));
    }

    private static void MarkUsed(XDocument sheet, bool[] used)
    {
        foreach (XElement cell in SheetReader.Cells(sheet.Root).Select(cell => cell.Cell).Where(cell => (string?)cell.Attribute("t") == "s"))
        {
            if (int.TryParse(WorkbookMap.Children(cell, "v").FirstOrDefault()?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                && index < used.Length)
            {
                used[index] = true;
            }
        }
    }

    private static void ReadCells(WorkbookMap map, SheetEntry sheet, XDocument document, IReadOnlyList<string> strings, List<BlankFinding> found)
    {
        SheetContents contents = SheetReader.Read(sheet.Name, document, strings);
        HashSet<int> hiddenRows = HiddenRows(document);
        List<CellRange> printed = PrintAreas(map, sheet.Name);
        bool[] smallColumns = SmallColumns(contents);

        // Very many cells may show one long text.
        Dictionary<string, bool> personal = new(ReferenceEqualityComparer.Instance);
        Dictionary<FindingKind, HashSet<CellAddress>> cells = [];
        void Add(FindingKind kind, CellAddress at)
        {
            if (!cells.TryGetValue(kind, out HashSet<CellAddress>? places))
            {
                cells[kind] = places = [];
            }

            places.Add(at);
        }

        foreach ((CellAddress at, CellValue value) in contents.Cells)
        {
            if (value.Formula is not null)
            {
                if (sheet.IsHidden && (value.Text ?? value.Number?.ToString(CultureInfo.InvariantCulture)) is not null)
                {
                    Add(FindingKind.SavedResultOnHiddenSheet, at);
                }

                continue;
            }

            if (sheet.IsHidden)
            {
                Add(value.Text is null ? FindingKind.NumberOnHiddenSheet : FindingKind.TextOnHiddenSheet, at);
            }
            else
            {
                CellAddress place = at;
                if (value.Text is null)
                {
                    Add(FindingKind.Number, at);
                }

                if (hiddenRows.Contains(at.Row) || smallColumns[at.Column])
                {
                    Add(FindingKind.InHiddenRowOrColumn, at);
                }

                if (printed.Count > 0 && !printed.Any(area => area.Contains(place)))
                {
                    Add(FindingKind.OutsidePrintArea, at);
                }
            }

            if (value.Text is not string text)
            {
                continue;
            }

            if (!personal.TryGetValue(text, out bool isPersonal))
            {
                personal[text] = isPersonal = Personal().IsMatch(text);
            }

            if (isPersonal)
            {
                Add(FindingKind.AddressOrLongNumber, at);
            }
        }

        found.AddRange(cells.OrderBy(kind => kind.Key).SelectMany(kind =>
            Ranges(kind.Value).Select(range => new BlankFinding(kind.Key, sheet.Label, range.ToString()))));
    }

    private static bool[] SmallColumns(SheetContents contents)
    {
        bool[] small = new bool[CellAddress.MaxColumn + 1];
        Array.Fill(small, contents.DefaultColumnWidth < SmallestColumnCharacters);
        foreach (ColumnWidth column in contents.Columns)
        {
            small.AsSpan(column.From, column.To - column.From + 1).Fill(column.Width < SmallestColumnCharacters);
        }

        return small;
    }

    private static HashSet<int> HiddenRows(XDocument document)
    {
        HashSet<int> hidden = [];
        int row = 0;
        foreach (XElement line in WorkbookMap.Children(WorkbookMap.Children(document.Root, "sheetData").FirstOrDefault(), "row"))
        {
            row = line.Attribute("r") is null ? row + 1 : SheetReader.Whole(line, "r");
            bool small = double.TryParse((string?)line.Attribute("ht"), NumberStyles.Float, CultureInfo.InvariantCulture, out double height)
                && height < SmallestRowPoints;
            if (small || (string?)line.Attribute("hidden") is "1" or "true")
            {
                hidden.Add(row);
            }
        }

        return hidden;
    }

    private static List<CellRange> PrintAreas(WorkbookMap map, string sheet)
    {
        string? areas = map.Names.FirstOrDefault(name => name.Name == "_xlnm.Print_Area" && name.Sheet == sheet)?.RefersTo;
        List<CellRange> ranges = [];
        if (areas?.Count(character => character == ',') > MostPrintAreas)
        {
            throw new WorkbookException("A sheet has more areas to print than the limit.");
        }

        foreach (string area in areas?.Split(',') ?? [])
        {
            if (SheetReference.TryParse(area, out (string? Sheet, CellRange Range) reference))
            {
                ranges.Add(reference.Range);
            }
        }

        return ranges;
    }

    private static void ReadLinks(WorkbookPackage package, SheetEntry sheet, List<BlankFinding> found)
    {
        string links = WorkbookMap.RelationshipsOf(sheet.Part);
        if (!package.Has(links))
        {
            return;
        }

        foreach (XElement link in WorkbookMap.Relationships(package.ReadXml(links)))
        {
            string id = (string?)link.Attribute("Id") ?? "";
            if (string.Equals((string?)link.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase))
            {
                found.Add(new BlankFinding(FindingKind.Link, sheet.Label, id));
            }
        }

        foreach (string part in TemplateCleaner.CommentParts(package, sheet))
        {
            XDocument comments = package.ReadXml(part);
            found.AddRange(comments.Descendants()
                .Where(element => element.Name.LocalName == "comment")
                .Select(comment => new BlankFinding(FindingKind.Comment, sheet.Label, (string?)comment.Attribute("ref") ?? "")));
            if (comments.Descendants().Any(element => element.Name.LocalName == "author" && element.Value.Trim().Length > 0))
            {
                found.Add(new BlankFinding(FindingKind.PersonalProperty, sheet.Label, "comment author"));
            }
        }
    }

    private static void ReadProperties(WorkbookPackage package, WorkbookMap map, List<BlankFinding> found)
    {
        foreach (string part in TemplateCleaner.PropertyParts(package))
        {
            found.AddRange(TemplateCleaner.PersonalProperties(package.ReadXml(part))
                .Where(element => element.Value.Trim().Length > 0)
                .Select(element => new BlankFinding(FindingKind.PersonalProperty, null, element.Name.LocalName)));
        }

        if (map.Workbook.Descendants().Any(element => element.Name.LocalName == "absPath"))
        {
            found.Add(new BlankFinding(FindingKind.SavedPath, null, map.WorkbookPart));
        }

        found.AddRange(TemplateCleaner.LinksToOtherWorkbooks(package).Select(part => new BlankFinding(FindingKind.SavedPath, null, part)));
        found.AddRange(package.Names
            .Where(name => PartsWithCopies.Any(copy => name.Contains(copy, StringComparison.OrdinalIgnoreCase)) && !name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            .Select(name => new BlankFinding(FindingKind.Part, null, name)));
    }

    /// <summary>The cells as few ranges: first down each column, then columns side by side over the same rows.</summary>
    private static List<CellRange> Ranges(HashSet<CellAddress> cells)
    {
        List<CellRange> ranges = [];
        Dictionary<(int Column, int From, int To), int> endingAt = [];
        foreach (IGrouping<int, CellAddress> column in cells.GroupBy(cell => cell.Column).OrderBy(column => column.Key))
        {
            int[] rows = [.. column.Select(cell => cell.Row).Order()];
            int start = rows[0];
            for (int i = 1; i <= rows.Length; i++)
            {
                if (i < rows.Length && rows[i] == rows[i - 1] + 1)
                {
                    continue;
                }

                CellRange run = new(new CellAddress(column.Key, start), new CellAddress(column.Key, rows[i - 1]));
                if (endingAt.Remove((column.Key - 1, run.From.Row, run.To.Row), out int beside))
                {
                    ranges[beside] = new CellRange(ranges[beside].From, run.To);
                }
                else
                {
                    beside = ranges.Count;
                    ranges.Add(run);
                }

                endingAt[(column.Key, run.From.Row, run.To.Row)] = beside;
                start = i < rows.Length ? rows[i] : 0;
            }
        }

        return ranges;
    }

    [GeneratedRegex(@"@\w|\d{9,}", RegexOptions.CultureInvariant)]
    private static partial Regex Personal();
}
