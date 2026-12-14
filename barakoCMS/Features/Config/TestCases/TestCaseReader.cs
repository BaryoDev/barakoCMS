using System.Text;
using System.Text.Json;
using barakoCMS.Features.Screens;

namespace barakoCMS.Features.Config.TestCases;

/// <summary>
/// Reads one case from its document, strictly: a field a case does not have is refused and named,
/// not skipped, so a server that does not know a field never reports success for a case it did not
/// read in full.
/// </summary>
internal static class TestCaseReader
{
    /// <summary>What a case is told about a field it does not have.</summary>
    internal const string NoSuchField = "a test case has no such field.";

    private static readonly JsonSerializerOptions Strict = new(ConfigJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>The case, or null with the reasons added to <paramref name="errors"/>.</summary>
    public static TestCaseBody? Read(string key, JsonElement document, List<string> errors)
    {
        var shown = ScreenShape.Quote(key);
        if (document.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{shown}': a test case is a JSON object.");
            return null;
        }

        if (Encoding.UTF8.GetByteCount(document.GetRawText()) > ConfigTestOptions.MaxCaseBytes)
        {
            errors.Add($"'{shown}': a test case is at most {ConfigTestOptions.MaxCaseBytes / 1024} KiB as JSON.");
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TestCaseBody>(document, Strict);
        }
        catch (JsonException ex)
        {
            errors.Add($"'{shown}': {Describe(ex)}");
            return null;
        }
    }

    /// <summary>The field the reader stopped at, and what is wrong with it, without the reader's own type names.</summary>
    private static string Describe(JsonException ex)
    {
        var field = ScreenShape.Quote((ex.Path ?? string.Empty).TrimStart('$', '.'), 120);
        if (field.Length == 0)
        {
            field = "the case";
        }

        return ex.Message.Contains("could not be mapped", StringComparison.Ordinal)
            ? $"{field}: {NoSuchField}"
            : $"{field}: the value is not the kind this field takes.";
    }
}
