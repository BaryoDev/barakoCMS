using System.Text.Json.Nodes;
using barakoCMS.Core.Validation;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Tenants.Exports;

/// <summary>
/// Leaves the <c>token</c> fields out of every entry in an archive. A token is a credential for the entry that holds it,
/// stored in clear in <c>Content.Data</c>, so a file that gets passed on must not carry it. The synchronous tenant export
/// and the config export drop the same fields.
/// </summary>
/// <remarks>
/// The fields come from the type definitions and never from the shape of a value, because a lower case hex id looks like a
/// token and real data would be lost. A type an account shares carries its definition outside the tenant, so every type is
/// resolved through <see cref="AccountContentTypes"/>. An entry whose type has no definition is not written: its token
/// fields cannot be told from data, so the export stops.
/// </remarks>
internal static class TenantExportContentTokens
{
    public const string Label = "Data (token field)";

    public static async Task<Func<JsonObject, IReadOnlyCollection<string>>> BuildAsync(
        IDocumentStore store, string slug, CancellationToken ct)
    {
        await using var session = store.QuerySession(TenantScopes.TenantIdFor(slug));
        var names = await session.Query<barakoCMS.Models.Content>().Select(c => c.ContentType).Distinct().ToListAsync(ct);
        var definitions = await AccountContentTypes.ResolveManyAsync(session, names, ct);

        var tokens = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, definition) in definitions)
        {
            tokens[name] = new HashSet<string>(
                (definition.Fields ?? []).Where(f => f is not null && TokenFields.IsToken(f.Type)).Select(f => f.Name),
                StringComparer.OrdinalIgnoreCase);
        }

        return entry => Redact(entry, tokens);
    }

    /// <summary>Removes the token fields of the entry's type from its data and answers the label once when it removed any.</summary>
    internal static IReadOnlyCollection<string> Redact(JsonObject entry, IReadOnlyDictionary<string, HashSet<string>> tokens)
    {
        var type = entry["ContentType"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (string.IsNullOrEmpty(type) || !tokens.TryGetValue(type, out var fields))
        {
            throw new TenantExportStopException(TenantExportMessages.UnknownContentType);
        }

        if (fields.Count == 0 || entry["Data"] is not JsonObject data)
        {
            return [];
        }

        // Enumerated, not looked up by name: the data can hold keys that differ only by case.
        var found = data.Select(p => p.Key).Where(fields.Contains).ToList();
        foreach (var key in found)
        {
            data.Remove(key);
        }

        return found.Count == 0 ? [] : [Label];
    }
}
