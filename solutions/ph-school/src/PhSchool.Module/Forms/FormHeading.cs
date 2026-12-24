using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;

namespace PhSchool.Module.Forms;

/// <summary>
/// The heading and the row numbers are read once for every form of a kind, and each form prints its own part of
/// them. What a form does not ask for of these is not sent to it, so the filler reports only a value somebody misses.
/// </summary>
internal static class FormHeading
{
    public static FormData AskedBy(BlankMap map, FormData values)
    {
        if (values is not FormObject given)
        {
            return values;
        }

        var asked = Paths(map).SelectMany(Steps).ToHashSet(StringComparer.Ordinal);
        return new FormObject(given.Fields
            .Where(f => f.Key != "gradeLevel" || asked.Contains(f.Key))
            .ToDictionary(f => f.Key, f => f.Value switch
            {
                FormObject school when f.Key == "school" => Only(school, name => asked.Contains($"school.{name}")),
                FormList rows => FormData.List(rows.Items.Select(r => r is FormObject row ? Only(row, name => name != "number" || asked.Contains($"{f.Key}.number")) : r)),
                _ => f.Value,
            }, StringComparer.Ordinal));
    }

    private static FormObject Only(FormObject from, Func<string, bool> keep) =>
        new(from.Fields.Where(f => keep(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal));

    /// <summary>A path and all it goes through, without row numbers: <c>rows.3.number.male</c> asks for <c>rows.number</c>.</summary>
    private static IEnumerable<string> Steps(string path)
    {
        var steps = path.Split('.').Where(step => !step.All(char.IsAsciiDigit)).ToArray();
        return steps.Select((_, last) => string.Join('.', steps[..(last + 1)]));
    }

    private static IEnumerable<string> Paths(BlankMap map)
    {
        static IEnumerable<string> Under(string list, IEnumerable<CellLayout> cells) =>
            cells.SelectMany(BlankParts.PathsOf).Select(p => p[0] == '/' ? p[1..] : $"{list}.{p}");

        return map.Sheets.SelectMany(s => s.Cells).SelectMany(BlankParts.PathsOf)
            .Concat(map.Sheets.SelectMany(s => s.Blocks).SelectMany(b => Under(b.List, b.Cells)))
            .Concat(map.Repeats.SelectMany(r => Under(r.List, r.Cells)));
    }
}
