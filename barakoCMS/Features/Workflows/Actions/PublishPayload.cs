using System.Text.Json;
using System.Text.RegularExpressions;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// What a Publish action may send: a JSON object of text values, whose placeholders come from a short
/// allowlist, and none of which names a field that is not Public.
/// </summary>
/// <remarks>
/// Nothing is sent unless the payload names it. The allowlist is the entry's id, type, status and two
/// timestamps, and <c>data.Field</c>. Anything else a template can reach (the author, the transition's
/// actor, links, a followed reference, a loop) is a person's data or a second entry's, and is refused
/// when the workflow is saved.
///
/// A step that resumes on a callback may also name <c>{{callback.url}}</c> and <c>{{callback.id}}</c>, as
/// they are written, with no format. Any other name under <c>callback.</c>, and a format on either, is
/// refused like any other placeholder outside the allowlist.
/// </remarks>
internal static class PublishPayload
{
    public const string PayloadParameter = "Payload";

    private static readonly HashSet<string> EntryNames = new(StringComparer.Ordinal)
    {
        "id", "contentType", "status", "createdAt", "updatedAt",
    };

    public const string CallbackUrlName = "callback.url";

    public const string CallbackIdName = "callback.id";

    /// <summary>The names a step that resumes on a callback may add to the allowlist.</summary>
    public static readonly IReadOnlyList<string> CallbackNames = [CallbackUrlName, CallbackIdName];

    private static readonly Regex DataName = new(@"\Adata\.(?<field>[A-Za-z0-9_]+)\z", RegexOptions.Compiled);

    /// <summary>The properties of the payload, or the reason it is not one.</summary>
    public static (Dictionary<string, string>? Properties, string? Error) Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, "Payload is required");
        if (json.Length > TemplateExpression.MaxTemplateLength) return (null, "Payload is too long");

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (null, "Payload must be a JSON object");

            var properties = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                    return (null, $"Payload property '{property.Name}' must be text. Name a field with a placeholder such as {{{{data.Title}}}}");

                properties[property.Name] = property.Value.GetString() ?? string.Empty;
            }

            return properties.Count == 0
                ? (null, "Payload must name at least one property, because nothing is sent unless it is named")
                : (properties, null);
        }
        catch (JsonException)
        {
            return (null, "Payload must be valid JSON");
        }
    }

    /// <summary>Whether the name is one of <see cref="CallbackNames"/>, in any casing.</summary>
    public static bool IsCallbackName(string name) =>
        CallbackNames.Any(callback => string.Equals(callback, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The placeholders in a value that the allowlist does not cover, and the data fields it does name.
    /// </summary>
    /// <param name="values">The values of the payload's properties.</param>
    /// <param name="allowCallback">Whether the step resumes on a callback, which adds <see cref="CallbackNames"/>.</param>
    public static (List<string> Refused, List<string> Fields) Placeholders(IEnumerable<string> values, bool allowCallback = false)
    {
        var refused = new List<string>();
        var fields = new List<string>();

        foreach (var value in values)
        {
            IReadOnlyList<TemplateHole> holes;
            try
            {
                holes = TemplateHoles.Scan(value);
            }
            catch (TemplateScanException ex)
            {
                refused.Add(ex.Message);
                continue;
            }

            foreach (var hole in holes)
            {
                var body = hole.Text[2..^2];
                var name = body.Split('|')[0].Trim();

                // An expression, a loop and a dataset row are not in the allowlist, whatever they read.
                if (hole.Form is HoleForm.Expression or HoleForm.LoopOpen or HoleForm.LoopClose)
                {
                    refused.Add("{{" + body.Trim() + "}}");
                    continue;
                }

                if (EntryNames.Contains(name)) continue;

                // Only as written: a format would be applied to the stand-in and not to the address.
                if (allowCallback && hole.Form == HoleForm.Plain && IsCallbackName(name))
                {
                    continue;
                }

                if (DataName.Match(name) is { Success: true } data)
                {
                    fields.Add(data.Groups["field"].Value);
                    continue;
                }

                refused.Add("{{" + body.Trim() + "}}");
            }
        }

        return (refused, fields);
    }

    /// <summary>
    /// The fields among <paramref name="fields"/> that the type does not mark Public, including a
    /// field the type does not declare, since nothing says it is safe to send.
    /// </summary>
    public static List<string> NonPublic(IEnumerable<string> fields, ContentTypeDefinition definition) =>
        fields
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => definition.Fields.FirstOrDefault(f =>
                f is not null && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } field
                || field.Sensitivity != SensitivityLevel.Public
                || Core.Validation.TokenFields.IsToken(field.Type))
            .ToList();

    /// <summary>Every problem with a payload, against the types the workflow fires for. Empty when it can be saved.</summary>
    /// <param name="json">The payload as the workflow stores it.</param>
    /// <param name="definitions">The types the workflow fires for.</param>
    /// <param name="allowCallback">Whether the step resumes on a callback, which adds <see cref="CallbackNames"/>.</param>
    public static List<string> Problems(string? json, IEnumerable<ContentTypeDefinition> definitions, bool allowCallback)
    {
        var (properties, error) = Parse(json);
        if (properties is null) return [error!];

        var problems = new List<string>();
        var (refused, fields) = Placeholders(properties.Values, allowCallback);

        foreach (var placeholder in refused.Distinct())
        {
            problems.Add(Refusal(placeholder, allowCallback));
        }

        foreach (var definition in definitions)
        {
            foreach (var field in NonPublic(fields, definition))
            {
                problems.Add($"Field '{field}' on '{definition.Name}' is not a declared Public field, so it cannot be published");
            }
        }

        return problems;
    }

    private static string Refusal(string placeholder, bool allowCallback)
    {
        var allowed = "id, contentType, status, createdAt, updatedAt or data.<Field>";
        if (allowCallback)
        {
            return $"{placeholder} cannot be published. Use id, contentType, status, createdAt, updatedAt, data.<Field>, {{{{callback.url}}}} or {{{{callback.id}}}}, written as is with no format";
        }

        return placeholder.Contains("callback.", StringComparison.OrdinalIgnoreCase)
            ? $"{placeholder} cannot be published. The callback address exists only on a Publish step that has ResumeOn set to callback. Otherwise use {allowed}"
            : $"{placeholder} cannot be published. Use {allowed}";
    }
}
