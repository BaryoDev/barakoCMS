using System.Text.RegularExpressions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Documents;

namespace PhSchool.Module.Forms;

/// <summary>A value a form writes once for each item of a list.</summary>
/// <param name="Items">The items the form has a place for, or null when it has pages for all of them.</param>
/// <param name="Paths">Where each value stands in the item, or in the whole data when it begins with a slash.</param>
/// <param name="FixedPlaces">True for a list with a number of places of its own, which stays blank as a whole when there is no list.</param>
internal sealed record ShapeList(string List, IReadOnlyList<int>? Items, IReadOnlyList<string> Paths, bool FixedPlaces);

/// <summary>What a form asks for, whether it is a blank, a Word file or a layout of our own.</summary>
/// <param name="Paths">Every value written once.</param>
internal sealed partial record FormShape(IReadOnlyList<string> Paths, IReadOnlyList<ShapeList> Lists)
{
    public static FormShape Of(BlankMap map) => new(
        [.. map.Sheets.SelectMany(s => s.Cells).SelectMany(PathsOf)],
        [
            .. map.Sheets.SelectMany(s => s.Blocks).Select(ToList),
            .. map.Repeats.Select(r => new ShapeList(r.List, [.. r.Places.Select(p => p.Item)], [.. r.Cells.SelectMany(PathsOf)], true)),
        ]);

    public static FormShape Of(FormLayout layout) => new(
        [.. layout.Sheets.SelectMany(s => s.Cells).SelectMany(PathsOf)], [.. layout.Sheets.SelectMany(s => s.Blocks).Select(ToList)]);

    public static FormShape Of(DocumentMap map) => new([.. map.Fields.Select(f => f.Bind).Distinct()], []);

    /// <summary>The first step of every path, such as <c>school</c>.</summary>
    public IReadOnlySet<string> Roots() => First(Paths.Concat(Lists.Select(l => l.List)).Concat(FromTheTop()));

    /// <summary>
    /// Everything the form asks for: the first step of each path, and for a list also the first step of what it
    /// asks of each item, such as <c>boys/lrn</c>. Two forms can both list boys and want different things of them.
    /// </summary>
    public IReadOnlySet<string> Asked() =>
        Roots().Concat(Lists.SelectMany(l => First(l.Paths.Where(p => p[0] != '/')).Select(r => $"{l.List}/{r}"))).ToHashSet(StringComparer.Ordinal);

    /// <summary>Every path from the top, with the name of its list and without the place in it.</summary>
    public IEnumerable<string> Whole() => Paths.Concat(FromTheTop()).Concat(Lists.SelectMany(l => l.Paths.Where(p => p[0] != '/').Select(p => $"{l.List}.{p}")));

    private IEnumerable<string> FromTheTop() => Lists.SelectMany(l => l.Paths).Where(p => p[0] == '/').Select(p => p[1..]);

    private static HashSet<string> First(IEnumerable<string> paths) => paths.Select(p => p.Split('.')[0]).ToHashSet(StringComparer.Ordinal);

    private static ShapeList ToList(BlockLayout block) => new(block.List, null, [.. block.Cells.SelectMany(PathsOf)], false);

    /// <summary>The paths a cell writes: its own, or each one in its template. A row number is not a value.</summary>
    private static IEnumerable<string> PathsOf(CellLayout cell) =>
        (cell.Bind is { Length: > 0 } bind ? Across(bind, cell.Across) : cell.Template is { } text ? InTemplate().Matches(text).Select(m => m.Groups[1].Value) : [])
        .Where(p => p[0] != '#');

    private static IEnumerable<string> Across(string path, int times) =>
        path.Contains('*', StringComparison.Ordinal) ? Enumerable.Range(0, times).Select(i => path.Replace("*", $"{i}", StringComparison.Ordinal)) : [path];

    [GeneratedRegex(@"(?<!\{)\{([^{}]+)\}")]
    private static partial Regex InTemplate();
}
