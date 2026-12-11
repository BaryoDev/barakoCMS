using System.Text.Json;
using System.Text.Json.Serialization;
using barakoCMS.Features.Config;

namespace barakoCMS.Features.Screens;

/// <summary>A screen as a config document holds it: the body a save takes, and the slug when the document writes one.</summary>
internal sealed class ScreenConfigBody : ScreenBody
{
    /// <summary>Allowed only when it is the screen's key, since a section given as an array takes its keys from <c>slug</c>.</summary>
    public string? Slug { get; set; }
}

/// <summary>
/// Reads one screen from its document, strictly: a property a screen does not have is refused and
/// named, so a server that does not know a property never reports success for a screen it did not
/// read in full.
/// </summary>
internal static class ScreenConfigReader
{
    private static readonly JsonSerializerOptions Strict = new(ConfigJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>The screen, or null with the reasons added to <paramref name="errors"/>, each led by the key.</summary>
    public static ScreenConfigBody? Read(string key, JsonElement document, List<string> errors)
    {
        var shown = ScreenShape.Quote(key);
        if (document.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{shown}': a screen is a JSON object.");
            return null;
        }

        ScreenConfigBody? body;
        try
        {
            body = JsonSerializer.Deserialize<ScreenConfigBody>(document, Strict);
        }
        catch (JsonException ex)
        {
            errors.Add($"'{shown}': {Describe(ex)}");
            return null;
        }

        if (body?.Slug is { } slug && !string.Equals(slug, key, StringComparison.Ordinal))
        {
            errors.Add($"'{shown}': slug: a screen's slug is its key, so a slug property must be '{shown}', not '{ScreenShape.Quote(slug)}'.");
            return null;
        }

        return body;
    }

    /// <summary>The property the reader stopped at, and what is wrong with it, without the reader's own type names.</summary>
    private static string Describe(JsonException ex)
    {
        var property = ScreenShape.Quote((ex.Path ?? string.Empty).TrimStart('$', '.'), 120);
        if (property.Length == 0)
        {
            property = "the screen";
        }

        return ex.Message.Contains("could not be mapped", StringComparison.Ordinal)
            ? $"{property}: a screen has no such property."
            : $"{property}: the value is not the kind this property takes.";
    }
}
