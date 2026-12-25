using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using Npgsql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;

namespace PhSchool.Module.Guards;

/// <summary>
/// One entry for each value, such as one mark for a learner and day, for the types that grow with the number of
/// learners. Core has the same rule, and its question reads every entry of the type each time it is asked.
/// </summary>
/// <remarks>The answer is core's own, so a caller sees no difference.</remarks>
internal static class UniqueEntries
{
    /// <summary>
    /// One paper of a kind for a learner and year. Kinds are one in any case and with any blanks around them, and the
    /// papers that say no year are of one year here.
    /// </summary>
    public const string OnePaper = "OneItemPerKindAndYear";

    private static readonly JsonElement Nothing = JsonSerializer.SerializeToElement(string.Empty);

    private sealed record Held(Content Entry, UniquenessRule Rule, IReadOnlyList<(string Field, JsonElement Value)> Values)
    {
        public string Key { get; } = $"unique:{Entry.ContentType}:{Rule.Name}:{JsonSerializer.Serialize(Values.Select(v => v.Value))}";
    }

    /// <param name="session">The session that is about to save.</param>
    /// <param name="entries">What it saves.</param>
    /// <param name="ct">Stops the reads.</param>
    /// <exception cref="ContentUniquenessException">Another entry holds the values.</exception>
    public static async Task CheckAsync(IDocumentSession session, IReadOnlyList<Content> entries, CancellationToken ct)
    {
        // Every save takes its locks in this order. A batch saves its steps one by one, so two batches can still wait on each other.
        var held = entries.SelectMany(HeldBy).OrderBy(h => h.Key, StringComparer.Ordinal).ToList();
        foreach (var one in held.DistinctBy(h => h.Key))
        {
            try
            {
                await SchoolLock.HoldAsync(session, one.Key, ct);
            }
            catch (Exception e) when (IsDeadlock(e))
            {
                session.EjectAllPendingChanges();
                throw ContentUniquenessException.InProgress(one.Entry.ContentType, one.Rule.Name, one.Rule.WhenState);
            }
        }

        Guid[] saving = [.. held.Select(h => h.Entry.Id).Distinct()];
        var here = held.CountBy(h => h.Key).ToDictionary();
        foreach (var one in held)
        {
            // An entry that held the values before may stay as it is, whoever else holds them.
            if ((here[one.Key] > 1 || await StoredAsync(session, one, e => e.Where(c => !c.Id.IsOneOf(saving)), ct))
                && !await StoredAsync(session, one, e => e.Where(c => c.Id == one.Entry.Id), ct))
            {
                session.EjectAllPendingChanges();
                throw new ContentUniquenessException(one.Entry.ContentType, one.Rule.Name, one.Rule.WhenState);
            }
        }
    }

    private static bool IsDeadlock(Exception e) =>
        e is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected } || (e.InnerException is { } inner && IsDeadlock(inner));

    private static Task<bool> StoredAsync(IDocumentSession session, Held held, Func<IQueryable<Content>, IQueryable<Content>> among, CancellationToken ct)
    {
        var type = held.Entry.ContentType;
        var conditions = held.Values.Select(v => v.Value.ValueKind != JsonValueKind.String ? $"{EntrySql.Json(v.Field)} = ?::jsonb"
            : IsKind(held.Rule, v.Field) ? $"lower(btrim({EntrySql.Text(v.Field)})) = ?"
            : v.Value.GetString()!.Length == 0 ? $"coalesce({EntrySql.Text(v.Field)}, '') = ?"
            : $"{EntrySql.Text(v.Field)} = ?");
        List<object> values = [.. held.Values.Select(v => v.Value.ValueKind == JsonValueKind.String ? v.Value.GetString()! : v.Value.GetRawText())];
        if (held.Rule.WhenState is { } state)
        {
            conditions = conditions.Append("coalesce(d.data ->> 'LifecycleState', ?) = ?");
            values.AddRange([SchoolTypeDefinitions.InitialState(type)!, state]);
        }

        var (sql, parameters) = (string.Join(" and ", conditions), values.ToArray());
        return among(session.Query<Content>().Where(c => c.ContentType == type && c.MatchesSql(sql, parameters))).AnyAsync(ct);
    }

    /// <summary>What an entry holds under the rules of its type. Without one of the values, or in another state, it holds nothing.</summary>
    private static IEnumerable<Held> HeldBy(Content entry)
    {
        foreach (var rule in SchoolTypeDefinitions.CheckedHere.GetValueOrDefault(entry.ContentType, []))
        {
            var values = rule.Fields.Select(f => (Field: f, Value: Compared(rule, f, ValueOf(entry, f)))).ToList();
            if (values.TrueForAll(v => v.Value is not null)
                && (rule.WhenState is null || rule.WhenState == (entry.LifecycleState ?? SchoolTypeDefinitions.InitialState(entry.ContentType))))
            {
                yield return new Held(entry, rule, [.. values.Select(v => (v.Field, v.Value!.Value))]);
            }
        }
    }

    private static bool IsKind(UniquenessRule rule, string field) => rule.Name == OnePaper && field == "Kind";

    private static JsonElement? Compared(UniquenessRule rule, string field, JsonElement? value) =>
        IsKind(rule, field) && value is { ValueKind: JsonValueKind.String } kind ? JsonSerializer.SerializeToElement(kind.GetString()!.Trim().ToLowerInvariant())
        : value ?? (rule.Name == OnePaper && field == "SchoolYear" ? Nothing : null);

    private static JsonElement? ValueOf(Content entry, string field)
    {
        if (entry.Data.GetValueOrDefault(field) is not { } value)
        {
            return null;
        }

        var element = JsonSerializer.SerializeToElement(value);
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String when element.GetString()!.Length == 0 => null,
            // As SchoolEntryHook writes an id. A write that runs no hook may spell it another way.
            JsonValueKind.String when Guid.TryParse(element.GetString(), out var id) => JsonSerializer.SerializeToElement(id.ToString()),
            // The division takes the zeros off the end, so 1 and 1.0 have one key.
            JsonValueKind.Number when element.TryGetDecimal(out var number) => JsonSerializer.SerializeToElement(number / 1.0000000000000000000000000000m),
            _ => element,
        };
    }
}
