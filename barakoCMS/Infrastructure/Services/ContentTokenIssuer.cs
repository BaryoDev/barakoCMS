using barakoCMS.Core.Validation;
using barakoCMS.Events;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// Fills and keeps the <c>token</c> fields of an entry, for <see cref="ContentWriter"/>.
/// </summary>
/// <remarks>
/// Here and not in an endpoint, because every route that writes an entry ends at the writer: the
/// create and update endpoints, an import, a push, a form, a sync, a workflow action, a transition
/// and a rollback. A rule kept in each of them is a rule one of them forgets.
///
/// On create the value is generated, whatever the event carried. On an update the stored value is
/// put back, whatever the event carried, and an entry that has none (it was written before its
/// type had the field) is given one.
///
/// Uniqueness rests on the randomness and is not looked up. A lookup could not use an index (the
/// field is a key inside the entry's JSON), so it was a scan of every entry of the type per token,
/// and a bulk import of N rows into a type of M entries was N scans of M rows, to guard against an
/// event that does not happen: among n tokens of L characters the chance that any two match is
/// below n squared over 2 to the power 5L + 1. At the shortest length (16, 80 bits) and a million
/// entries that is about 4 in 10 to the 13. The tokens one writer issues are still kept apart,
/// which costs nothing.
///
/// The computed fields are worked out here too, last, from the data the entry is about to hold, so
/// the value stored always agrees with the inputs stored beside it.
///
/// A token is never logged.
///
/// The field a type's numbering rule fills is the server's in the same way once the entry exists:
/// an update puts the stored number back, so a number cannot be rewritten by any route either.
/// </remarks>
internal sealed class ContentTokenIssuer(IDocumentSession session, ILogger? log = null)
{
    private readonly Dictionary<string, Owned> _fields = new(StringComparer.Ordinal);

    /// <summary>What the server owns in a type's entries: its token fields, and the field its numbering rule fills. <c>Fields</c> is every field, which the computed ones read their inputs' types from.</summary>
    private sealed record Owned(IReadOnlyList<FieldDefinition> Tokens, string? Number, IReadOnlyList<FieldDefinition> Fields)
    {
        public static readonly Owned Nothing = new([], null, []);

        /// <summary>The rollup fields, whose values the drain writes and no other write may.</summary>
        public IEnumerable<FieldDefinition> Rollups => Fields.Where(f => f.Rollup is not null);
    }
    private readonly HashSet<string> _issued = new(StringComparer.Ordinal);

    /// <summary>Gives a new entry its tokens, discarding whatever the event carried under those fields.</summary>
    public async Task IssueAsync(ContentCreated created, CancellationToken ct)
    {
        var owned = await OwnedAsync(created.ContentType, ct);
        foreach (var field in owned.Tokens)
        {
            RemoveKeys(created.Data, field.Name);
            created.Data[field.Name] = NewToken(field);
        }

        // A new entry holds no rollup value. The drain sets it, as it does for every header.
        foreach (var rollup in owned.Rollups)
        {
            RemoveKeys(created.Data, rollup.Name);
        }

        ComputedFields.Apply(owned.Fields, created.Data, log);
    }

    /// <summary>
    /// Puts the entry's stored tokens into a data update, discarding whatever the event carried
    /// under those fields. An event that is not a data update is left alone.
    /// </summary>
    /// <param name="content">The entry as stored, before the event is applied to it.</param>
    public async Task KeepAsync(Content content, object @event, CancellationToken ct)
    {
        if (@event is not ContentUpdated updated)
            return;

        var owned = await OwnedAsync(content.ContentType, ct);
        KeepNumber(content, updated, owned.Number);

        foreach (var field in owned.Tokens)
        {
            // Read before anything is removed: a caller in process may hand over the entry's own
            // dictionary as the event's data.
            var storedKey = content.Data.Keys.FirstOrDefault(k => Matches(k, field.Name));
            var stored = storedKey is null ? null : content.Data[storedKey];

            RemoveKeys(updated.Data, field.Name);

            if (storedKey is not null && TokenFields.IsWellFormed(stored))
                updated.Data[storedKey] = stored!;
            else
                updated.Data[field.Name] = NewToken(field);
        }

        KeepRollups(content, updated, owned);
        ComputedFields.Apply(owned.Fields, updated.Data, log);
    }

    /// <summary>Puts the stored rollup values back, so an update that leaves them out does not drop them.</summary>
    private static void KeepRollups(Content content, ContentUpdated updated, Owned owned)
    {
        foreach (var field in owned.Rollups)
        {
            var storedKey = content.Data.Keys.FirstOrDefault(k => Matches(k, field.Name));
            var stored = storedKey is null ? null : content.Data[storedKey];

            RemoveKeys(updated.Data, field.Name);
            if (storedKey is not null && stored is not null)
            {
                updated.Data[storedKey] = stored;
            }
        }
    }

    /// <summary>Puts the stored number back into a data update, or leaves the field out when the entry has none.</summary>
    private static void KeepNumber(Content content, ContentUpdated updated, string? field)
    {
        if (field is null)
        {
            return;
        }

        var storedKey = content.Data.Keys.FirstOrDefault(k => Matches(k, field));
        var stored = storedKey is null ? null : content.Data[storedKey];

        RemoveKeys(updated.Data, field);
        if (storedKey is not null && stored is not null)
        {
            updated.Data[storedKey] = stored;
        }
    }

    /// <summary>The token fields and numbered field of a type, read once per type for the life of this writer.</summary>
    /// <remarks>
    /// The name is matched ignoring case, as the singleton cap matches it, so an entry created as
    /// TICKET under a type named ticket still gets the type's tokens. A name with no definition is
    /// not remembered, because a later write in the same unit may follow the type's creation.
    /// </remarks>
    private async Task<Owned> OwnedAsync(string contentType, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return Owned.Nothing;

        if (_fields.TryGetValue(contentType, out var cached))
            return cached;

        // A Marten session never answers null here. A test double of one can, and a write that
        // cannot read the type's definition has no token field it could be owed.
        var types = session.Query<ContentTypeDefinition>();
        if (types is null)
            return Owned.Nothing;

        var lowered = contentType.ToLower();
        var definitions = await types
            .Where(d => d.Name.ToLower() == lowered)
            .ToListAsync(ct);

        var definition = definitions.FirstOrDefault(d => d.Name == contentType) ?? definitions.FirstOrDefault();
        if (definition is null)
            return Owned.Nothing;

        var owned = new Owned(
            (definition.Fields ?? []).Where(f => f is not null && TokenFields.IsToken(f.Type)).ToList(),
            definition.Numbering is { Field.Length: > 0 } rule ? rule.Field : null,
            (definition.Fields ?? []).Where(f => f is not null).ToList());

        _fields[contentType] = owned;
        return owned;
    }

    private string NewToken(FieldDefinition field) => NewToken(field, _issued);

    /// <summary>
    /// A new token for <paramref name="field"/> that is not in <paramref name="issued"/>, which it joins. Here so a tenant
    /// import gives its entries tokens by the same generator the writer uses.
    /// </summary>
    internal static string NewToken(FieldDefinition field, ISet<string> issued)
    {
        string token;
        do
        {
            token = TokenFields.Generate(TokenFields.LengthOf(field));
        }
        while (!issued.Add(token));

        return token;
    }

    internal static void RemoveKeys(Dictionary<string, object> data, string name)
    {
        foreach (var key in data.Keys.Where(k => Matches(k, name)).ToList())
            data.Remove(key);
    }

    private static bool Matches(string key, string name) =>
        string.Equals(key, name, StringComparison.OrdinalIgnoreCase);
}
