using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Content;

/// <summary>What the save rules said about an update: the refusal if there is one, and how many fields they wrote.</summary>
internal sealed record SaveRulesOutcome(string? Refusal, int Derived);

/// <summary>
/// The checks a type's own rules and hooks make on the data an update is about to store, shared by
/// <c>PUT /api/contents/{id}</c> and the routes that rewrite one entry on a tenant's behalf, so a
/// rule or hook that refuses one refuses the other the same way.
/// </summary>
internal static class ContentSaveChecks
{
    /// <summary>
    /// Runs the type's save rules on the data as it will be stored, which an update replaces whole.
    /// Fields a rule wrote are put into <paramref name="data"/>, before the schema checks it.
    /// </summary>
    public static async Task<SaveRulesOutcome> RunRulesAsync(
        IRuleEngine engine, barakoCMS.Models.Content existing, Dictionary<string, object> data,
        Guid userId, IDocumentSession session, CancellationToken ct)
    {
        // Copied key by key: a field sent under two spellings is the validator's to refuse, not a crash.
        var working = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in data)
        {
            working[key] = value;
        }

        var before = new Dictionary<string, object?>(working, StringComparer.OrdinalIgnoreCase);

        var result = await engine.EvaluateAsync(RuleWhen.Save,
            new RuleContext(existing.ContentType, existing.Id, working, existing, null, null, null, userId, session), ct);
        if (!result.Passed)
        {
            return new SaveRulesOutcome(result.Message ?? "A rule failed.", 0);
        }

        var derived = working
            .Where(p => p.Value is not null && (!before.TryGetValue(p.Key, out var old) || !Equals(old, p.Value)))
            .ToList();
        foreach (var (key, value) in derived)
        {
            data[data.Keys.FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) ?? key] = value!;
        }

        return new SaveRulesOutcome(null, derived.Count);
    }

    /// <summary>
    /// The type's before-save hooks, then the total held to its lines, which runs after them on the
    /// data that will be stored: a total could otherwise be edited out of step from either side.
    /// </summary>
    public static async Task<List<string>> BeforeSaveErrorsAsync(
        IContentLifecycleRunner lifecycle, IQuerySession session, barakoCMS.Models.Content existing,
        Dictionary<string, object> data, Guid userId, CancellationToken ct)
    {
        var errors = (await lifecycle.RunBeforeSaveAsync(existing.ContentType, existing.Id, data, existing.Data, userId, ct)).ToList();
        if (errors.Count == 0)
        {
            errors.AddRange(await LineTotals.CheckUpdateAsync(session, existing, data, ct));
        }

        return errors;
    }
}
