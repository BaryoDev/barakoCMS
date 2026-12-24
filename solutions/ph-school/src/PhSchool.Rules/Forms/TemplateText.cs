using System.Text;

namespace PhSchool.Rules.Forms;

/// <summary>Splits <c>Page {#page} of {#pages}</c> into text and paths.</summary>
internal static class TemplateText
{
    public readonly record struct Part(string Value, bool IsPath);

    /// <summary>Null when a brace is not closed, not opened or empty.</summary>
    public static IReadOnlyList<Part>? Split(string template)
    {
        List<Part> parts = [];
        StringBuilder text = new();
        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            if (c is '{' or '}' && i + 1 < template.Length && template[i + 1] == c)
            {
                text.Append(c);
                i++;
                continue;
            }

            if (c == '}')
            {
                return null;
            }

            if (c != '{')
            {
                text.Append(c);
                continue;
            }

            int end = template.IndexOf('}', i);
            if (end <= i + 1)
            {
                return null;
            }

            AddText(parts, text);
            parts.Add(new Part(template[(i + 1)..end], IsPath: true));
            i = end;
        }

        AddText(parts, text);
        return parts;
    }

    public static string Join(IEnumerable<Part> parts, Func<string, string> changePath) => string.Concat(parts.Select(part =>
        part.IsPath
            ? $"{{{changePath(part.Value)}}}"
            : part.Value.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal)));

    private static void AddText(List<Part> parts, StringBuilder text)
    {
        if (text.Length > 0)
        {
            parts.Add(new Part(text.ToString(), IsPath: false));
            text.Clear();
        }
    }
}
