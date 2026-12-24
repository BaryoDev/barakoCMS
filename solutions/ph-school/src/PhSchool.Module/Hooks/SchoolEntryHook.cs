using barakoCMS.Core.Interfaces;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Keeps every school entry stored one way: the type and field names as declared, dates as yyyy-MM-dd
/// and ids hyphenated in lower case.
/// </summary>
/// <remarks>
/// Core keeps what a caller typed, and later reads match it exactly. An entry spelled another way
/// would then be left out of a class list or a balance without an error. A field nobody declared is
/// refused, since core has no sensitivity to mask it by.
/// </remarks>
internal sealed class SchoolEntryHook : IContentLifecycleHook
{
    public string ContentType => IContentLifecycleHook.AnyType;

    public async Task<IReadOnlyList<string>> BeforeSaveAsync(IContentHookContext context, CancellationToken ct)
    {
        if (SchoolTypeDefinitions.CanonicalName(context.ContentType) is not { } name)
        {
            return [];
        }

        if (context.ContentType != name)
        {
            return [$"The content type is spelled '{name}'."];
        }

        var definition = await context.Reader.GetContentTypeAsync(name, ct);
        if (definition is null)
        {
            return [$"This school has no '{name}' content type. Run the school setup first."];
        }

        var errors = new List<string>();
        foreach (var (key, value) in context.Data.ToList())
        {
            var field = definition.Fields.FirstOrDefault(f => string.Equals(f.Name, key, StringComparison.OrdinalIgnoreCase));
            if (field is null)
            {
                errors.Add($"'{name}' was sent a field it does not declare.");
                continue;
            }

            context.Data.Remove(key);
            context.Data[field.Name] = Written(field.Type, value);
            if (field.Type == "date" && value is string { Length: > 0 } day && !EntryReader.TryDate(day, out _))
            {
                errors.Add($"Field '{field.Name}' takes a date written yyyy-MM-dd.");
            }
        }

        return errors;
    }

    private static object Written(string type, object value) =>
        type is "uuid" or "reference" && value is string text && Guid.TryParse(text, out var id) ? id.ToString() : value;
}
