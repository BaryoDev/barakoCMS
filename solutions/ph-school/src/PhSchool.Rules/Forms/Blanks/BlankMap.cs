#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Text.Json;

namespace PhSchool.Rules.Forms.Blanks;

/// <summary>
/// Says which cell of an official blank takes which value. The blank itself is never part of this system:
/// a school supplies it, and a copy is filled.
/// </summary>
/// <param name="Source">The order the blank was drawn for, as the blank itself states it.</param>
/// <param name="DrawnFor">In plain words, the rules and the grading periods the blank assumes.</param>
/// <param name="Anchors">Printed text that has to be where the map expects it before another version of the blank is filled.</param>
/// <param name="Open">Parts nobody has decided how to fill. They stay blank.</param>
public sealed record BlankMap(
    string Form,
    string Title,
    BlankFile Blank,
    RuleSource Source,
    string DrawnFor,
    IReadOnlyList<BlankAnchor> Anchors,
    IReadOnlyList<BlankSheet> Sheets,
    IReadOnlyList<BlankRepeat>? Repeats = null,
    IReadOnlyList<OpenCells>? Open = null)
{
    // A map only places values, so the page a layout needs is never used.
    private static readonly PageSetup NoPage = new(PaperSize.A4, PageOrientation.Portrait);

    public IReadOnlyList<BlankRepeat> Repeats { get; init; } = Repeats ?? [];

    public IReadOnlyList<OpenCells> Open { get; init; } = Open ?? [];

    public static BlankMap Parse(string json)
    {
        BlankMap map;
        try
        {
            map = JsonSerializer.Deserialize(json, FormLayoutJson.Default.BlankMap)
                ?? throw new FormLayoutException(["The map is empty."]);
        }
        catch (JsonException error)
        {
            throw new FormLayoutException([error.Message]);
        }

        IReadOnlyList<string> problems = map.Check();
        return problems.Count == 0 ? map : throw new FormLayoutException(problems);
    }

    public IReadOnlyList<string> Check()
    {
        List<string> problems = [];
        HashSet<string> sheets = new(Sheets.Select(sheet => sheet.Name), StringComparer.Ordinal);
        problems.AddRange(Anchors.Select(anchor => anchor.Sheet)
            .Concat(Open.Select(open => open.Sheet))
            .Concat(Repeats.SelectMany(repeat => repeat.Places).Select(place => place.Sheet))
            .Where(name => !sheets.Contains(name))
            .Distinct()
            .Select(name => $"The map uses sheet '{name}' without listing it."));
        problems.AddRange(Anchors.Where(anchor => !CellAddress.TryParse(anchor.At, out _)).Select(anchor => $"'{anchor.At}' is not a cell address."));
        problems.AddRange(Open.Where(open => !CellRange.TryParse(open.Range, out _)).Select(open => $"'{open.Range}' is not a cell range."));
        if (Anchors.Count == 0)
        {
            problems.Add("The map has no anchor.");
        }

        if (problems.Count > 0)
        {
            return problems;
        }

        FormLayout layout = ToLayout(_ => true);
        problems.AddRange(layout.Check());
        problems.AddRange(MappedOpenCells(layout));
        return problems;
    }

    /// <summary>The map as a layout, with the repeated parts written out for the items that are there.</summary>
    internal FormLayout ToLayout(Func<(string List, int Item), bool> isThere)
    {
        List<SheetLayout> sheets = [];
        foreach (BlankSheet sheet in Sheets)
        {
            List<CellLayout> cells = [.. sheet.Cells];
            foreach (BlankRepeat repeat in Repeats)
            {
                foreach (BlankPlace place in repeat.Places.Where(place => place.Sheet == sheet.Name && isThere((repeat.List, place.Item))))
                {
                    cells.AddRange(repeat.Cells.Select(cell => ForItem(cell, $"{repeat.List}.{place.Item}", place.RowsDown)));
                }
            }

            sheets.Add(new SheetLayout(sheet.Name, NoPage, Cells: cells, Blocks: sheet.Blocks));
        }

        return new FormLayout(Form, Title, Source, sheets);
    }

    private static CellLayout ForItem(CellLayout cell, string item, int rowsDown)
    {
        string Rooted(string path) => path[0] switch
        {
            '#' => path,
            '/' => path[1..],
            _ => $"{item}.{path}",
        };

        // An address that cannot be read stays as it is, for the check to name.
        string at = CellAddress.TryParse(cell.At, out CellAddress address) ? address.Offset(0, rowsDown).ToString() : cell.At;
        IReadOnlyList<TemplateText.Part>? parts = cell.Template is null ? null : TemplateText.Split(cell.Template);
        return cell with
        {
            At = at,
            Bind = string.IsNullOrEmpty(cell.Bind) ? cell.Bind : Rooted(cell.Bind),
            Template = parts is null ? cell.Template : TemplateText.Join(parts, Rooted),
        };
    }

    private IEnumerable<string> MappedOpenCells(FormLayout layout)
    {
        foreach (SheetLayout sheet in layout.Sheets)
        {
            List<CellRange> open = [.. Open.Where(open => open.Sheet == sheet.Name).Select(open => CellRange.Parse(open.Range))];
            IEnumerable<CellLayout> cells = sheet.Cells.Concat(sheet.Blocks.SelectMany(block => block.Cells));
            foreach (CellLayout cell in cells.Where(cell => CellAddress.TryParse(cell.At, out CellAddress at) && open.Any(range => range.Contains(at))))
            {
                yield return $"{sheet.Name}!{cell.At} is both mapped and open.";
            }
        }
    }
}

/// <param name="Name">What the file is called in <c>forms/blanks.tsv</c>, not what the site calls it.</param>
/// <param name="Sha256">Lower case hex of the file the map was made from.</param>
public sealed record BlankFile(string Name, string Sha256, string SourcePage);

public sealed record BlankAnchor(string Sheet, string At, string Text);

public sealed record BlankSheet(
    string Name,
    IReadOnlyList<CellLayout>? Cells = null,
    IReadOnlyList<BlockLayout>? Blocks = null)
{
    public IReadOnlyList<CellLayout> Cells { get; init; } = Cells ?? [];

    public IReadOnlyList<BlockLayout> Blocks { get; init; } = Blocks ?? [];
}

/// <summary>
/// A part of the blank printed several times, one for each item of a list, such as one school year of a
/// scholastic record. A place with no item stays blank.
/// </summary>
/// <param name="Cells">With the addresses of a place that is zero rows down, and paths that start at the item.</param>
public sealed record BlankRepeat(string List, IReadOnlyList<BlankPlace> Places, IReadOnlyList<CellLayout> Cells);

/// <param name="Item">Counted from 0.</param>
public sealed record BlankPlace(int Item, string Sheet, int RowsDown = 0);

public sealed record OpenCells(string Sheet, string Range, string Reason);
