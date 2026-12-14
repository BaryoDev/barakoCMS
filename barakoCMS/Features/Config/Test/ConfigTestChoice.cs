using System.Text.Json;
using barakoCMS.Features.Config.TestCases;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// Which of the cases a call holds are run, and why a call is refused for the cases it names. The checks need only the
/// keys of the cases, so they run before a scratch tenant is made.
/// </summary>
internal static class ConfigTestChoice
{
    /// <summary>The most refusals one answer lists. More are counted.</summary>
    public const int MaxErrors = 20;

    private const int ShownKey = 60;

    /// <summary>What the route says to do about too many cases: run some of them.</summary>
    public const string NameSomeAdvice = "Name some of them in only.";

    /// <summary>What an apply says, since it has no <c>only</c> and runs every case the tenant holds.</summary>
    public const string RaiseAdvice =
        "Raise Config:Tests:MaxCasesPerRun (at most 100), or send requireTests as false.";

    /// <summary>The keys of the cases the overlay carries, which are the cases the scratch tenant will hold.</summary>
    public static List<string> KeysIn(JsonElement overlay) =>
        overlay.ValueKind == JsonValueKind.Object
        && overlay.TryGetProperty(TestCaseConfigProvider.SectionName, out var tests)
        && tests.ValueKind == JsonValueKind.Object
            ? [.. tests.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)]
            : [];

    /// <summary>
    /// The keys to run, in key order. When <paramref name="only"/> names a key nothing holds, or more cases would run than
    /// a call allows, <paramref name="errors"/> says so (at most <see cref="MaxErrors"/> of them) and
    /// <paramref name="omitted"/> counts the ones left out.
    /// </summary>
    public static List<string> Choose(
        IReadOnlyList<string> stored, IReadOnlyList<string>? only, ConfigTestRouteOptions options, out List<string> errors, out int omitted,
        string advice = NameSomeAdvice)
    {
        errors = [];
        omitted = 0;
        var chosen = stored.ToList();
        if (only is not null)
        {
            var keys = stored.ToHashSet(StringComparer.Ordinal);
            var missing = only.Distinct(StringComparer.Ordinal).Where(k => !keys.Contains(k)).ToList();
            errors.AddRange(missing.Take(MaxErrors).Select(k =>
                $"only names the case '{ConfigTestText.Clean(k, ShownKey)}', and neither the document nor the tenant has it."));
            omitted = Math.Max(0, missing.Count - MaxErrors);
            var wanted = only.ToHashSet(StringComparer.Ordinal);
            chosen = stored.Where(wanted.Contains).ToList();
        }

        if (chosen.Count > options.MaxCasesPerRun)
        {
            errors.Add($"{chosen.Count} cases is more than one call runs ({options.MaxCasesPerRun}). {advice}");
        }

        return chosen;
    }
}
