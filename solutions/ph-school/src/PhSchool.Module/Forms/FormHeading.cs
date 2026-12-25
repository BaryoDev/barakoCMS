using PhSchool.Rules.Forms;

namespace PhSchool.Module.Forms;

/// <summary>
/// The heading and the row numbers are read once for every form of a kind, and each form prints its own part of
/// them. What a form does not ask for of these is not sent to it, so the filler reports only a value somebody misses.
/// </summary>
internal static class FormHeading
{
    public static FormData AskedBy(FormShape shape, FormData values)
    {
        if (values is not FormObject given)
        {
            return values;
        }

        var asked = shape.Whole().SelectMany(Steps).ToHashSet(StringComparer.Ordinal);
        return new FormObject(given.Fields
            .Where(f => f.Key is not ("gradeLevel" or "trackStrand") || asked.Contains(f.Key))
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
}
