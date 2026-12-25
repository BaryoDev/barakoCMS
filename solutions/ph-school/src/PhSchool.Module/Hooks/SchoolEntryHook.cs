using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Keeps every school entry stored one way: the type and field names as declared, each value of the kind its
/// field declares, dates as yyyy-MM-dd, ids hyphenated in lower case, and the names of people cleaned.
/// </summary>
/// <remarks>
/// Core keeps what a caller typed, and later reads match it exactly. An entry spelled another way
/// would then be left out of a class list or a balance without an error. A field nobody declared is
/// refused, since core has no sensitivity to mask it by.
/// </remarks>
internal sealed class SchoolEntryHook(BatchLocks locks) : IContentLifecycleHook
{
    public string ContentType => IContentLifecycleHook.AnyType;

    public async Task<IReadOnlyList<string>> BeforeSaveAsync(IContentHookContext context, CancellationToken ct)
    {
        if (SchoolTypeDefinitions.CanonicalName(context.ContentType) is not { } name)
        {
            return [];
        }

        await locks.HoldAsync(ct);
        if (context.ContentType != name)
        {
            return [$"The content type is spelled '{name}'."];
        }

        var definition = await context.Reader.GetContentTypeAsync(name, ct);
        if (definition is null)
        {
            return [$"This school has no '{name}' content type. Run the school setup first."];
        }

        return Write(context.Data, definition);
    }

    /// <summary>Spells the fields as declared and writes their values one way. Returns what stops it.</summary>
    internal static IReadOnlyList<string> Write(Dictionary<string, object> data, ContentTypeDefinition definition)
    {
        var name = definition.Name;
        var errors = new List<string>();
        foreach (var (key, value) in data.ToList())
        {
            var field = definition.Fields.FirstOrDefault(f => string.Equals(f.Name, key, StringComparison.OrdinalIgnoreCase));
            if (field is null)
            {
                errors.Add($"'{name}' was sent a field it does not declare.");
                continue;
            }

            data.Remove(key);
            data[field.Name] = Written(field.Type, value);
            if (FieldValues.Wants(field.Type, value) is { } wants)
            {
                errors.Add($"Field '{field.Name}' takes {wants}.");
            }
        }

        TrimGroups(data, name);
        errors.AddRange(CleanNames(data, definition));
        return errors;
    }

    private static void TrimGroups(IDictionary<string, object> data, string type)
    {
        foreach (var field in SchoolTypeDefinitions.GroupedBy.GetValueOrDefault(type, []))
        {
            if (!data.TryGetValue(field, out var typed) || typed is not string text)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                data.Remove(field);
            }
            else
            {
                data[field] = SchoolMapper.OneLine(text);
            }
        }
    }

    private static IEnumerable<string> CleanNames(IDictionary<string, object> data, ContentTypeDefinition type)
    {
        foreach (var name in SchoolTypeDefinitions.NamesOfPeople.GetValueOrDefault(type.Name, []))
        {
            if (!data.TryGetValue(name, out var typed) || typed is not string text)
            {
                continue;
            }

            var clean = PersonNames.Clean(text);
            if (clean.Value is not null)
            {
                data[name] = clean.Value;
            }
            else if (clean.Problems.Count > 0)
            {
                yield return $"Field '{name}': {string.Join(" ", clean.Problems.Where(p => p.Blocks).Select(p => p.Message))}";
            }
            else if (type.Fields.Any(f => f.Name == name && f.IsRequired))
            {
                yield return $"Field '{name}' is blank.";
            }
            else
            {
                data.Remove(name);
            }
        }
    }

    private static object Written(string type, object value) =>
        type is "uuid" or "reference" && value is string text && Guid.TryParse(text, out var id) ? id.ToString() : value;
}
