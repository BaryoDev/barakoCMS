using System.Text.Json;

namespace barakoCMS.Features.Workflows.Decisions;

/// <summary>One answer a Decision offers: the id an answer names and the label a person reads.</summary>
internal sealed record DecisionOption(string Id, string Label);

/// <summary>
/// The options of a Decision step and the limits on them. The save check, the step and the routes all
/// read them through here, so what is refused at save is what is refused at run time.
/// </summary>
/// <remarks>
/// An option id is checked against this shape wherever it is used and against the stored list when an
/// answer names it. It is never used as a name, a key or a path before then: it becomes part of a
/// parameter name (<c>Branch.</c> and the id) only after it has matched an option the author wrote.
/// A label is plain text with no markup, and core never renders it as HTML.
/// </remarks>
internal static class DecisionOptions
{
    public const string Parameter = "Options";
    public const int MinCount = 2;
    public const int MaxCount = 8;
    public const int MaxIdLength = 40;
    public const int MaxLabelLength = 80;
    public const int MaxTitleLength = 200;
    public const int MaxRoleLength = 100;

    /// <summary>Whether the text is an option id: 1 to 40 characters of a to z, 0 to 9, underscore and hyphen.</summary>
    public static bool IsId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength) return false;

        foreach (var c in id)
        {
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')) return false;
        }

        return true;
    }

    /// <summary>The problem with a label, or null: 1 to 80 characters, no markup, no hidden characters, no placeholder.</summary>
    public static string? LabelProblem(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "An option label is required.";
        if (label.Length > MaxLabelLength) return $"An option label is at most {MaxLabelLength} characters.";

        return label.AsSpan().IndexOfAny('<', '>') >= 0 || label.Contains("{{", StringComparison.Ordinal) || label.Any(IsHidden)
            ? "An option label is plain text, with no markup, placeholder, control or format characters."
            : null;
    }

    /// <summary>The text with control, format (bidi marks among them) and separator characters taken out, then trimmed.</summary>
    public static string Clean(string? text) => new string((text ?? string.Empty).Where(c => !IsHidden(c)).ToArray()).Trim();

    private static bool IsHidden(char c) =>
        char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator;

    /// <summary>
    /// Reads the <c>Options</c> text: a JSON list of objects with a string <c>id</c> and a string
    /// <c>label</c>, 2 to 8 of them, ids unique. The problem names the rule and never echoes a value.
    /// </summary>
    public static bool TryParse(string? json, out List<DecisionOption> options, out string? problem)
    {
        options = [];
        problem = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            problem = "Options is required: a list of {\"id\", \"label\"} objects.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                problem = "Options must be a JSON list of {\"id\", \"label\"} objects.";
                return false;
            }

            if (document.RootElement.GetArrayLength() is < MinCount or > MaxCount)
            {
                problem = $"Options must list {MinCount} to {MaxCount} options.";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (!TryReadOption(element, out var option, out problem)) return false;

                if (!seen.Add(option!.Id))
                {
                    problem = "Option ids must be different from one another.";
                    return false;
                }

                options.Add(option);
            }

            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            problem = "Options must be a JSON list of {\"id\", \"label\"} objects.";
            return false;
        }
    }

    private static bool TryReadOption(JsonElement element, out DecisionOption? option, out string? problem)
    {
        option = null;
        problem = null;
        string? id = null;
        string? label = null;

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, "id", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String) id ??= property.Value.GetString();
                else if (string.Equals(property.Name, "label", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String) label ??= property.Value.GetString();
            }
        }

        if (!IsId(id))
        {
            problem = $"An option id is 1 to {MaxIdLength} characters of a to z, 0 to 9, underscore and hyphen.";
            return false;
        }

        if (LabelProblem(label) is { } labelProblem)
        {
            problem = labelProblem;
            return false;
        }

        option = new DecisionOption(id!, label!);
        return true;
    }

    /// <summary>The options as the task entry keeps them, for display only.</summary>
    public static string Serialize(IEnumerable<DecisionOption> options) =>
        JsonSerializer.Serialize(options.Select(o => new { id = o.Id, label = o.Label }));
}
