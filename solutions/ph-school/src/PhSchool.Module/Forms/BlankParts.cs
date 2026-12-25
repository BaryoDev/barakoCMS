using PhSchool.Rules.Forms;

namespace PhSchool.Module.Forms;

/// <summary>A part of a form that came out blank.</summary>
/// <param name="Part">A path without row numbers, such as <c>boys.lrn</c>.</param>
/// <param name="Blank">How many of its values are blank.</param>
/// <param name="Of">How many values it has, not counting rows with nobody in them.</param>
internal sealed record BlankPart(string Part, int Blank, int Of, string Why);

/// <summary>Compares what a form asks for with what there was, so nothing stays blank without being said.</summary>
internal static class BlankParts
{
    /// <summary>Shown when a form has no reason for a blank part, which a test takes for a mistake.</summary>
    public const string NoReason = "Nothing is recorded for it.";

    public static IReadOnlyList<BlankPart> Of(FormShape shape, FormContent content) =>
    [
        .. Asked(shape, content.Values)
            .Select(v => (v.Part, v.IsBlank, Why: Why(v.Part, content.WhyBlank)))
            .GroupBy(v => v.Why?.Part ?? v.Part)
            .Where(g => g.Any(v => v.IsBlank))
            .Select(g => new BlankPart(g.Key, g.Count(v => v.IsBlank), g.Count(), g.First().Why?.Message ?? NoReason)),
    ];

    /// <summary>Every value the form shows. One written in two cells is counted twice, as a person sees it.</summary>
    private static IEnumerable<(string Part, bool IsBlank)> Asked(FormShape shape, FormData values)
    {
        foreach (var path in shape.Paths)
        {
            yield return (WithoutRows(path), IsBlank(values.Find(path)));
        }

        foreach (var list in shape.Lists)
        {
            foreach (var path in Places(list, values, blank: false).SelectMany(item => list.Paths.Select(p => p[0] == '/' ? p[1..] : $"{list.List}.{item}.{p}")))
            {
                yield return (WithoutRows(path), IsBlank(values.Find(path)));
            }
        }

        // An item that is blank as a whole is one blank, and not one for each value it could have had.
        foreach (var (list, _) in shape.Lists.SelectMany(l => Places(l, values, blank: true).Select(item => (l.List, item))).Distinct())
        {
            yield return (list, true);
        }

        foreach (var list in shape.Lists.Where(l => l.FixedPlaces).Select(l => l.List).Distinct().Where(l => values.Find(l) is FormBlank))
        {
            yield return (list, true);
        }
    }

    /// <summary>The places on the form for the items of a list that are blank as a whole, or for the others.</summary>
    private static IEnumerable<int> Places(ShapeList list, FormData values, bool blank)
    {
        var items = (values.Find(list.List) as FormList)?.Items ?? [];
        return (list.Items ?? Enumerable.Range(0, items.Count)).Where(i => i < items.Count && items[i] is FormBlank == blank);
    }

    private static bool IsBlank(FormData? value) => value is null or FormBlank;

    private static string WithoutRows(string path) => string.Join('.', path.Split('.').Where(step => !step.All(char.IsAsciiDigit)));

    private static FormNote? Why(string part, IReadOnlyList<FormNote> reasons) => reasons
        .Where(r => part == r.Part || part.StartsWith($"{r.Part}.", StringComparison.Ordinal))
        .MaxBy(r => r.Part.Length);
}
