using System.Text.RegularExpressions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;

namespace PhSchool.Module.Forms;

/// <summary>A part of a form that came out blank.</summary>
/// <param name="Part">A path without row numbers, such as <c>boys.lrn</c>.</param>
/// <param name="Blank">How many of its values are blank.</param>
/// <param name="Of">How many values it has, not counting rows with nobody in them.</param>
internal sealed record BlankPart(string Part, int Blank, int Of, string Why);

/// <summary>Compares what a map asks for with what there was, so nothing stays blank without being said.</summary>
internal static partial class BlankParts
{
    /// <summary>Shown when a form has no reason for a blank part, which a test takes for a mistake.</summary>
    public const string NoReason = "Nothing is recorded for it.";

    public static IReadOnlyList<BlankPart> Of(BlankMap map, FormContent content) =>
    [
        .. Asked(map, content.Values)
            .Select(v => (v.Part, v.IsBlank, Why: Why(v.Part, content.WhyBlank)))
            .GroupBy(v => v.Why?.Part ?? v.Part)
            .Where(g => g.Any(v => v.IsBlank))
            .Select(g => new BlankPart(g.Key, g.Count(v => v.IsBlank), g.Count(), g.First().Why?.Message ?? NoReason)),
    ];

    /// <summary>The paths a cell writes: its own, or each one in its template. A row number is not a value.</summary>
    public static IEnumerable<string> PathsOf(CellLayout cell) =>
        (cell.Bind is { Length: > 0 } bind ? [bind] : cell.Template is { } text ? InTemplate().Matches(text).Select(m => m.Groups[1].Value) : [])
        .Where(p => p[0] != '#');

    /// <summary>Every value the form shows. One written in two cells is counted twice, as a person sees it.</summary>
    private static IEnumerable<(string Part, bool IsBlank)> Asked(BlankMap map, FormData values)
    {
        foreach (var path in map.Sheets.SelectMany(s => s.Cells).SelectMany(PathsOf))
        {
            yield return (WithoutRows(path), IsBlank(values.Find(path)));
        }

        var rows = map.Sheets.SelectMany(s => s.Blocks).SelectMany(b => Enumerable.Range(0, Count(values, b.List)).Select(i => (b.List, Item: i, b.Cells)))
            .Concat(map.Repeats.SelectMany(r => r.Places.Where(p => p.Item < Count(values, r.List)).Select(p => (r.List, p.Item, r.Cells))));
        foreach (var (list, item, cells) in rows)
        {
            foreach (var path in cells.SelectMany(PathsOf))
            {
                var whole = path[0] == '/' ? path[1..] : $"{list}.{item}.{path}";
                yield return (WithoutRows(whole), IsBlank(values.Find(whole)));
            }
        }

        foreach (var list in map.Repeats.Select(r => r.List).Distinct().Where(l => values.Find(l) is FormBlank))
        {
            yield return (list, true);
        }
    }

    private static int Count(FormData values, string list) => (values.Find(list) as FormList)?.Items.Count ?? 0;

    private static bool IsBlank(FormData? value) => value is null or FormBlank;

    private static string WithoutRows(string path) => string.Join('.', path.Split('.').Where(step => !step.All(char.IsAsciiDigit)));

    private static FormNote? Why(string part, IReadOnlyList<FormNote> reasons) => reasons
        .Where(r => part == r.Part || part.StartsWith($"{r.Part}.", StringComparison.Ordinal))
        .MaxBy(r => r.Part.Length);

    [GeneratedRegex(@"(?<!\{)\{([^{}]+)\}")]
    private static partial Regex InTemplate();
}
