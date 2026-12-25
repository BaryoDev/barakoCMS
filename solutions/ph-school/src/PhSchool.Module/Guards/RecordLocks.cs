using System.Text.RegularExpressions;
using barakoCMS.Models;
using Marten;
using Npgsql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;

namespace PhSchool.Module.Guards;

/// <summary>
/// Keeps an erase and a save that names the erased record apart. Each takes a lock on the record, the save one that
/// other saves can share, and holds it until it is stored. Whichever comes second then sees what the first one did.
/// </summary>
internal static partial class RecordLocks
{
    public const string Gone = "A record that this one names was erased a moment ago. Read the list again and choose another one.";

    private static readonly IReadOnlyDictionary<string, string[]> References = SchoolTypeDefinitions.All()
        .ToDictionary(t => t.Name, t => t.Fields.Where(f => f.Type == "reference").Select(f => f.Name).ToArray(), StringComparer.OrdinalIgnoreCase);

    /// <param name="session">The session that is about to save.</param>
    /// <param name="going">What it erases.</param>
    /// <param name="saving">What it saves, also of types the school made.</param>
    /// <param name="ct">Stops the reads.</param>
    public static async Task HoldAsync(IDocumentSession session, Guid[] going, IReadOnlyList<Content> saving, CancellationToken ct)
    {
        var named = await NamedAsync(session, saving, ct);
        // Every save takes them in this order. A batch saves its steps one by one, so two batches can still wait on each other.
        var locks = going.Concat(named.SelectMany(n => n.Ids)).Distinct().Order().ToList();
        if (locks.Count == 0)
        {
            return;
        }

        await session.BeginTransactionAsync(ct);
        try
        {
            await session.QueryAsync<string>(
                """
                select case when r.goes then pg_advisory_xact_lock(hashtextextended(r.name, 0))::text else pg_advisory_xact_lock_shared(hashtextextended(r.name, 0))::text end
                from unnest(?, ?) as r(name, goes)
                """,
                ct, locks.Select(id => $"phschool:{session.TenantId.Length}:{session.TenantId}:record:{id}").ToArray(), locks.Select(going.Contains).ToArray());
        }
        catch (Exception e) when (IsDeadlock(e))
        {
            session.EjectAllPendingChanges();
            throw new SchoolRecordRefusedException(GradeHook.ChangedMeanwhile);
        }

        await RefuseGoneAsync(session, going, saving, named, ct);
    }

    /// <summary>A name that points at nothing now. One that was already stored like that stays, or the entry could never be put right.</summary>
    private static async Task RefuseGoneAsync(
        IDocumentSession session, Guid[] going, IReadOnlyList<Content> saving, IReadOnlyList<(Content Entry, Guid[] Ids)> named, CancellationToken ct)
    {
        Guid[] ids = [.. named.SelectMany(n => n.Ids).Distinct()];
        if (ids.Length == 0)
        {
            return;
        }

        // On the connection of the write, which has what an earlier step of the same batch stored.
        var there = (await session.QueryAsync<Guid>(
            $"select d.id from {session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_contents d where d.tenant_id = ? and d.id = ANY(?)", ct, session.TenantId, ids)).ToHashSet();
        there.UnionWith(saving.Select(s => s.Id));
        there.ExceptWith(going);
        var dangling = named.Where(n => n.Ids.Any(id => !there.Contains(id))).ToList();
        if (dangling.Count == 0)
        {
            return;
        }

        var before = await StoredNow.LoadAsync(session, [.. dangling.Select(d => d.Entry.Id)], ct);
        if (dangling.Any(d => d.Ids.Any(id => !there.Contains(id) && !(before.TryGetValue(d.Entry.Id, out var stored) && stored.Data.Values.SelectMany(IdsIn).Contains(id)))))
        {
            throw new SchoolRecordRefusedException(Gone);
        }
    }

    private static async Task<IReadOnlyList<(Content Entry, Guid[] Ids)>> NamedAsync(IDocumentSession session, IReadOnlyList<Content> saving, CancellationToken ct)
    {
        var named = new List<(Content, Guid[])>();
        var ofTheSchool = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in saving)
        {
            // A type or a field the school made itself is looked up, and only when something in it could be a reference.
            var known = References.GetValueOrDefault(entry.ContentType);
            var declared = SchoolTypeDefinitions.FieldNames(entry.ContentType) ?? [];
            var fields = known ?? [];
            if (entry.Data.Any(d => !declared.Contains(d.Key) && IdsIn(d.Value).Any()))
            {
                if (!ofTheSchool.TryGetValue(entry.ContentType, out var made))
                {
                    ofTheSchool[entry.ContentType] = made = await MadeHereAsync(session, entry.ContentType, ct);
                }

                fields = [.. fields.Concat(made).Distinct()];
            }

            Guid[] ids = [.. entry.Data.Where(d => fields.Contains(d.Key, StringComparer.OrdinalIgnoreCase)).SelectMany(d => IdsIn(d.Value)).Distinct()];
            if (ids.Length > 0)
            {
                named.Add((entry, ids));
            }
        }

        return named;
    }

    /// <summary>The fields of a type of this school that point at school records.</summary>
    private static async Task<string[]> MadeHereAsync(IDocumentSession session, string type, CancellationToken ct)
    {
        var name = type.ToLowerInvariant();
        var definitions = await session.Query<ContentTypeDefinition>().Where(t => t.Name.ToLower() == name).ToListAsync(ct);
        return
        [
            .. definitions.SelectMany(t => t.Fields)
                .Where(f => string.Equals(f.Type, "reference", StringComparison.OrdinalIgnoreCase) && f.ReferenceType is { } to && References.ContainsKey(to))
                .Select(f => f.Name),
        ];
    }

    private static IEnumerable<Guid> IdsIn(object? value) => value switch
    {
        null or bool or int or long or decimal or double or DateTime => [],
        Guid id => [id],
        string text => Ids().Matches(text).Select(m => Guid.Parse(m.Value)),
        _ => Ids().Matches(System.Text.Json.JsonSerializer.Serialize(value)).Select(m => Guid.Parse(m.Value)),
    };

    private static bool IsDeadlock(Exception e) =>
        e is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected } || (e.InnerException is { } inner && IsDeadlock(inner));

    [GeneratedRegex("[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}")]
    private static partial Regex Ids();
}
