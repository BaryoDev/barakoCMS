using System.Text;
using System.Text.Json;
using barakoCMS.Features.Screens;

namespace barakoCMS.Features.Config.TestCases;

/// <summary>
/// Reads one case from its document, strictly: a field a case does not have is refused and named,
/// not skipped, so a server that does not know a field never reports success for a case it did not
/// read in full.
/// </summary>
/// <remarks>
/// The one exception is for a caller that goes on to check the case against the kinds this server has: with
/// <c>keepModuleKeys</c> the keys of <c>expect</c> and <c>when</c> the reader does not map are kept in <c>Extra</c>, since only
/// the kinds modules added can say whether one is theirs, and the rules refuse every key none of them owns, in the same words.
/// Any other caller gets the strict reader.
/// </remarks>
internal static class TestCaseReader
{
    /// <summary>What a case is told about a field it does not have.</summary>
    internal const string NoSuchField = "a test case has no such field.";

    private static readonly JsonSerializerOptions Strict = new(ConfigJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>The case, or null with the reasons added to <paramref name="errors"/>.</summary>
    /// <param name="keepModuleKeys">Keep the keys of <c>expect</c> and <c>when</c> that no part of core reads, for the rules to judge.</param>
    public static TestCaseBody? Read(string key, JsonElement document, List<string> errors, bool keepModuleKeys = false)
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
            var body = JsonSerializer.Deserialize<TestCaseBody>(document, Strict);
            if (!keepModuleKeys && Unmapped(body) is { } field)
            {
                errors.Add($"'{shown}': {field}: {NoSuchField}");
                return null;
            }

            return body;
        }
        catch (JsonException ex)
        {
            errors.Add($"'{shown}': {Describe(ex)}");
            return null;
        }
    }

    /// <summary>The first key of <c>expect</c> or <c>when</c> that no part of core reads, as the reader names a field, or null.</summary>
    private static string? Unmapped(TestCaseBody? body)
    {
        if (body?.When?.Extra is { Count: > 0 } when)
        {
            return $"when.{ScreenShape.Quote(when.Keys.First(), 120)}";
        }

        return body?.Expect?.Extra is { Count: > 0 } expect ? $"expect.{ScreenShape.Quote(expect.Keys.First(), 120)}" : null;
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
