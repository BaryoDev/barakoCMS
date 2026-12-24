#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhSchool.Rules.Forms.Blanks;

/// <summary>
/// Says which cell of an official blank takes which value. The blank itself is never part of this system:
/// a school supplies it, and a copy is filled.
/// </summary>
/// <param name="Source">The order the blank was drawn for, as the blank itself states it.</param>
/// <param name="DrawnFor">In plain words, the rules and the grading periods the blank assumes.</param>
/// <param name="Anchors">Printed text that has to be where the map expects it before another version of the blank is filled.</param>
/// <param name="Clear">Cells somebody left something in. The filler always empties them. Addresses and reasons only, never what is there.</param>
/// <param name="Merge">
/// Cells the blank splits too narrow to write in. The filler makes one cell of them and says so, because the
/// form is changed there.
/// </param>
/// <param name="Shorten">
/// Cells too narrow for a value as the form asks for it, such as a date without its year. The filler says so
/// wherever it writes one.
/// </param>
/// <param name="Formulas">Every cell of the blank with a formula. Another version may have them there and nowhere else.</param>
/// <param name="Reviewed">What <see cref="BlankScan"/> points at in this blank, after somebody looked and found it to be part of the form.</param>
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
    IReadOnlyList<OpenCells>? Open = null,
    IReadOnlyList<LeftoverCells>? Clear = null,
    IReadOnlyList<ReviewedFinding>? Reviewed = null,
    IReadOnlyList<ChangedCells>? Merge = null,
    IReadOnlyList<ChangedCells>? Shorten = null,
    IReadOnlyList<CellsWithFormulas>? Formulas = null)
{
    // A map only places values, so the page a layout needs is never used.
    private static readonly PageSetup NoPage = new(PaperSize.A4, PageOrientation.Portrait);

    public IReadOnlyList<BlankRepeat> Repeats { get; init; } = Repeats ?? [];

    public IReadOnlyList<OpenCells> Open { get; init; } = Open ?? [];

    public IReadOnlyList<LeftoverCells> Clear { get; init; } = Clear ?? [];

    public IReadOnlyList<ReviewedFinding> Reviewed { get; init; } = Reviewed ?? [];

    public IReadOnlyList<ChangedCells> Merge { get; init; } = Merge ?? [];

    public IReadOnlyList<ChangedCells> Shorten { get; init; } = Shorten ?? [];

    public IReadOnlyList<CellsWithFormulas> Formulas { get; init; } = Formulas ?? [];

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
            .Concat(Merge.Concat(Shorten).Select(cells => cells.Sheet))
            .Concat(Repeats.SelectMany(repeat => repeat.Places).Select(place => place.Sheet))
            .Where(name => !sheets.Contains(name))
            .Distinct()
            .Select(name => $"The map uses sheet '{name}' without listing it."));
        problems.AddRange(Anchors.Where(anchor => !CellAddress.TryParse(anchor.At, out _)).Select(anchor => $"'{anchor.At}' is not a cell address."));
        problems.AddRange(Open.Where(open => !CellRange.TryParse(open.Range, out _)).Select(open => $"'{open.Range}' is not a cell range."));
        problems.AddRange(Open.Where(open => CellRange.TryParse(open.Range, out CellRange range)
                && open.Printed.Keys.Any(at => !CellAddress.TryParse(at, out CellAddress cell) || !range.Contains(cell)))
            .Select(open => $"{open.Sheet}!{open.Range} says what is printed in another cell."));
        problems.AddRange(Formulas.SelectMany(cells => cells.Each).Where(range => !CellRange.TryParse(range, out _)).Select(range => $"'{range}' is not a cell range."));
        problems.AddRange(Clear.Select(cells => cells.Range).Where(range => !CellRange.TryParse(range, out _)).Select(range => $"'{range}' is not a cell range."));
        problems.AddRange(Clear.Where(cells => cells.Reason.Length == 0).Select(cells => $"{cells.Sheet}!{cells.Range} is cleared without a reason."));
        problems.AddRange(Merge.Where(rows => !CellRange.TryParse(rows.Range, out CellRange range) || range.From.Column == range.To.Column)
            .Select(rows => $"'{rows.Range}' has no cells to make one of."));
        problems.AddRange(Merge.Where(rows => rows.Reason.Length == 0).Select(rows => $"{rows.Sheet}!{rows.Range} is merged without a reason."));
        problems.AddRange(Shorten.Where(cells => !CellRange.TryParse(cells.Range, out _)).Select(cells => $"'{cells.Range}' is not a cell range."));
        problems.AddRange(Shorten.Where(cells => cells.Reason.Length == 0).Select(cells => $"{cells.Sheet}!{cells.Range} is shortened without a reason."));
        problems.AddRange(Reviewed.Where(reviewed => reviewed.Reason.Length == 0).Select(reviewed => $"{reviewed.Place} is reviewed without a reason."));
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
        problems.AddRange(MappedTwice(layout, "open", Open.Select(open => (open.Sheet, open.Range))));
        problems.AddRange(MappedTwice(layout, "cleared", Clear.Select(clear => (clear.Sheet, clear.Range))));
        problems.AddRange(MappedTwice(layout, "hidden by a merged cell", Merge.Select(rows => (rows.Sheet, AfterTheFirst(rows.Range)))));
        problems.AddRange(layout.Sheets.SelectMany(AllCells).Where(cell => !KeepsPrintedWords(cell.Cell)).Select(cell => $"{cell.Sheet}!{cell.Cell.At} does not keep the printed words."));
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

    internal bool HasFormulaAt(string sheet, CellAddress at) =>
        Formulas.Any(cells => cells.Sheet == sheet && cells.Each.Any(range => CellRange.Parse(range).Contains(at)));

    /// <summary>What the scan finds in a file that neither the map nor the filler deals with.</summary>
    internal IReadOnlyList<BlankFinding> NotReviewed(IEnumerable<BlankFinding> findings) => [.. findings.Where(finding => !IsReviewed(finding))];

    private bool IsReviewed(BlankFinding finding)
    {
        if (finding.Sheet is null || !CellRange.TryParse(finding.Place, out CellRange cells))
        {
            return Reviewed.Any(reviewed => reviewed.Sheet == finding.Sheet && reviewed.Place == finding.Place);
        }

        List<CellRange> known = [.. Reviewed
            .Where(reviewed => reviewed.Sheet == finding.Sheet)
            .SelectMany(reviewed => reviewed.Place.Split(' '))
            .Where(place => CellRange.TryParse(place, out _))
            .Select(CellRange.Parse)];
        return cells.Cells().All(cell => known.Any(range => range.Contains(cell)));
    }

    private static IEnumerable<(string Sheet, CellLayout Cell)> AllCells(SheetLayout sheet) =>
        sheet.Cells.Concat(sheet.Blocks.SelectMany(block => block.Cells)).Select(cell => (sheet.Name, cell));

    private static IEnumerable<string> MappedTwice(FormLayout layout, string how, IEnumerable<(string Sheet, string Range)> ranges)
    {
        List<(string Sheet, CellRange Range)> places = [.. ranges.Select(range => (range.Sheet, CellRange.Parse(range.Range)))];
        return layout.Sheets.SelectMany(AllCells)
            .Where(cell => CellAddress.TryParse(cell.Cell.At, out CellAddress at) && places.Any(place => place.Sheet == cell.Sheet && place.Range.Contains(at)))
            .Select(cell => $"{cell.Sheet}!{cell.Cell.At} is both mapped and {how}.");
    }

    private static string AfterTheFirst(string range)
    {
        CellRange cells = CellRange.Parse(range);
        return new CellRange(cells.From.Offset(1, 0), cells.To).ToString();
    }

    private static bool KeepsPrintedWords(CellLayout cell) =>
        cell.Printed is null
        || (cell.Replaces is null && cell.Template is not null
            && TemplateText.Split(cell.Template) is IReadOnlyList<TemplateText.Part> parts
            && string.Concat(parts.Select(part => part.IsPath ? " " : part.Value)) is string said
            && Words(said) == Words(cell.Printed));

    internal static string Words(string? text) =>
        string.Join(' ', (text ?? "").Replace('_', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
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

/// <summary>Cells where a filled copy is not as the official form has it, and why, in words for the person who prints it.</summary>
/// <param name="Range">Where cells are merged, each row of it becomes one cell.</param>
public sealed record ChangedCells(string Sheet, string Range, string Reason)
{
    public override string ToString() => $"{Sheet}!{Range}";
}

/// <param name="Printed">What the blank prints in some of the cells, by address. Anything else there was written by somebody.</param>
public sealed record OpenCells(string Sheet, string Range, string Reason, IReadOnlyDictionary<string, string>? Printed = null)
{
    public IReadOnlyDictionary<string, string> Printed { get; init; } = Printed ?? new Dictionary<string, string>();
}

/// <param name="Sheet">A sheet name, or <c>#2</c> for the second sheet when it is hidden.</param>
/// <param name="Ranges">With a space between them.</param>
public sealed record CellsWithFormulas(string Sheet, string Ranges)
{
    [JsonIgnore]
    public IReadOnlyList<string> Each { get; } = Ranges.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

/// <param name="Sheet">A sheet name, or <c>#2</c> for the second sheet when it is hidden, since such a name may be a person's.</param>
public sealed record LeftoverCells(string Sheet, string Range, string Reason);

/// <param name="Sheet">As the scan gives it. Null for something about the file itself.</param>
/// <param name="Place">Ranges with a space between them, or the name of the part as the scan gives it.</param>
public sealed record ReviewedFinding(string? Sheet, string Place, string Reason);
