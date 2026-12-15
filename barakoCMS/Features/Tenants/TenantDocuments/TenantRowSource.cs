using System.Linq.Expressions;
using System.Text.RegularExpressions;
using barakoCMS.Infrastructure.Multitenancy;
using System.Text.Json;
using JasperFx;
using Marten;
using Marten.Linq.MatchesSql;

namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>How a source tells one tenant's rows from another's.</summary>
internal enum TenantKey
{
    /// <summary>The tenant id column of a conjoined table. Read through a session opened for the tenant.</summary>
    Conjoined,

    /// <summary>A value in the row, such as <c>TenantSlug</c>, or the row's id. The table is shared.</summary>
    Slug,
}

/// <summary>
/// One place a tenant's data lives, and how to count it. Export, erase and archive read the same
/// list, so a place missed here is missed by all of them.
/// </summary>
internal abstract class TenantRowSource
{
    protected TenantRowSource(string name, Type? documentType, TenantKey key, string keyedBy)
    {
        Name = name;
        DocumentType = documentType;
        Key = key;
        KeyedBy = keyedBy;
    }

    /// <summary>The document type's name, or the name of the table or stream store.</summary>
    public string Name { get; }

    /// <summary>The document type, or null for a source that is not one (the event store, a counter table).</summary>
    public Type? DocumentType { get; }

    public TenantKey Key { get; }

    /// <summary>What tells the tenant's rows apart: <c>tenant id</c>, or the members the filter reads.</summary>
    public string KeyedBy { get; }

    /// <summary>How many rows the tenant has here. Another tenant's rows are never counted.</summary>
    public abstract Task<long> CountAsync(IDocumentStore store, string tenantSlug, CancellationToken ct);

    /// <summary>
    /// Up to <paramref name="batchSize"/> of the tenant's rows after the key <paramref name="after"/> (null for the
    /// first page), in key order, as the JSON the store holds, one array element per row. Another tenant's
    /// rows are never in a page. The default tenant is refused: the export does not cover it.
    /// </summary>
    /// <exception cref="NotSupportedException">The source is not one a row by row export reads.</exception>
    public virtual Task<TenantRawPage> ReadRawPageAsync(
        IDocumentStore store, string tenantSlug, string? after, int batchSize, CancellationToken ct) =>
        throw new NotSupportedException($"{Name} is not read as rows.");

    /// <summary>
    /// True when <paramref name="row"/>, decoded into this source's document type, belongs to the handle <paramref name="tenantSlug"/>.
    /// Read from the declaration the export reads rows with, so the two cannot disagree. An import asks it of every row of an
    /// archive, which is the operator's file and not to be trusted to name its own tenant.
    /// </summary>
    /// <exception cref="NotSupportedException">The source is not a document an import decodes.</exception>
    public virtual bool IsRowOf(object row, string tenantSlug) =>
        throw new NotSupportedException($"{Name} is not a document a row can be checked on.");

    /// <summary>
    /// The id the one row of this source has for the handle, when it is derived from the slug and not chosen, such as the
    /// settings rows. Null for a source whose ids are free. <see cref="IsRowOf"/> requires it, so a row with the right
    /// slug and another handle's id cannot plant settings there.
    /// </summary>
    public virtual object? DerivedIdOf(string tenantSlug) => null;

    /// <summary>A guess of the bytes the tenant's rows take once written, for the size cap at the request.</summary>
    public virtual async Task<long> EstimateBytesAsync(IDocumentStore store, string tenantSlug, CancellationToken ct) =>
        await CountAsync(store, tenantSlug, ct) * AssumedRowBytes;

    /// <summary>What a row is taken to weigh when nothing better is known.</summary>
    protected const long AssumedRowBytes = 1024;

    /// <summary>
    /// Removes up to <paramref name="batchSize"/> of the tenant's rows and returns how many it removed,
    /// so a caller loops until it returns zero. One call is one transaction, and rows another tenant
    /// holds are never touched. Safe to call again after a failure: what it did not reach is still there.
    /// </summary>
    public abstract Task<int> EraseBatchAsync(IDocumentStore store, string tenantSlug, int batchSize, CancellationToken ct);

    /// <summary>
    /// Removes up to <paramref name="limit"/> rows of a table whose <paramref name="column"/> holds
    /// <paramref name="tenantId"/>, and says how many the delete statement removed. Through the session
    /// and not a bare connection, so a database that enforces tenancy sees the partition the session
    /// was opened for. The statement runs in the session's own transaction, and a queued no-op makes the
    /// save commit it: a session commits only work it has queued, and a transaction it never saved is
    /// rolled back when the session ends.
    /// </summary>
    internal static async Task<int> DeleteLimitedAsync(
        IDocumentSession session, string table, string column, string tenantId, int limit, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        var removed = await session.QueryAsync<int>(
            $"with gone as (delete from {table} where ctid in (select ctid from {table} where {column} = ? limit ?) returning 1) "
            + "select count(*)::int from gone",
            ct, tenantId, limit);
        var rows = removed.Single();
        session.QueueSqlCommand("select 1");
        await session.SaveChangesAsync(ct);
        return rows;
    }

    /// <summary>A session that sees one partition of a conjoined table, named by the id Marten stores.</summary>
    internal static IQuerySession OpenPartition(IDocumentStore store, string partition) => store.QuerySession(partition);

    /// <summary>The same partition, on a session that can write.</summary>
    internal static IDocumentSession OpenWritePartition(IDocumentStore store, string partition) => store.LightweightSession(partition);

    /// <summary>
    /// The partitions that hold a tenant's conjoined rows. The default tenant is Marten's default
    /// partition, the way <c>TenantSessionFactory</c> opens it, and also the one literally named
    /// <c>default</c>, which a session opened with the slug and not the Marten id writes to: the
    /// workflow log redaction pass reads both for the same reason.
    /// </summary>
    internal static IReadOnlyList<string> PartitionsOf(string tenantSlug) =>
        tenantSlug == Models.Tenant.DefaultSlug
            ? [TenantScopes.TenantIdFor(tenantSlug), Models.Tenant.DefaultSlug]
            : [TenantScopes.TenantIdFor(tenantSlug)];

    /// <summary>
    /// The one partition of a tenant a row by row read covers. The default tenant is two partitions and
    /// is not exported, so asking for it is a mistake and not an empty answer.
    /// </summary>
    internal static string SinglePartition(string tenantSlug) =>
        tenantSlug == Models.Tenant.DefaultSlug
            ? throw new ArgumentException("The default tenant is not read row by row.", nameof(tenantSlug))
            : TenantScopes.TenantIdFor(tenantSlug);

    /// <summary>Adds up a count over each partition of the tenant.</summary>
    protected static async Task<long> SumAsync(string tenantSlug, Func<string, Task<long>> countPartition)
    {
        long total = 0;
        foreach (var partition in PartitionsOf(tenantSlug))
        {
            total += await countPartition(partition);
        }

        return total;
    }

    /// <summary>
    /// One page of a document query as raw stored JSON, ordered by the document's key and starting after
    /// <paramref name="after"/>. The elements are cut out of the array Marten writes without being read into
    /// objects, so a row is the bytes the store holds.
    /// </summary>
    internal static async Task<TenantRawPage> RawPageAsync<T>(
        IDocumentStore store, IQueryable<T> rows, string? after, int batchSize, CancellationToken ct) where T : class
    {
        var mapping = MappingOf(store, typeof(T));
        var idName = mapping.IdMember.Name;
        var query = rows;
        if (after is not null)
        {
            var id = ParseKey(after, mapping.IdType);
            query = query.Where(x => x.MatchesSql("d.id > ?", id));
        }

        await using var buffer = new MemoryStream();
        await query.OrderBySql("d.id").Take(batchSize).StreamJsonArray(buffer, ct);
        var lines = SplitArray(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        return new TenantRawPage(lines, lines.Count == 0 ? null : KeyOf(lines[^1], idName));
    }

    internal static Marten.Schema.DocumentMapping MappingOf(IDocumentStore store, Type type) =>
        store.Options.AllKnownDocumentTypes().OfType<Marten.Schema.DocumentMapping>().Single(m => m.DocumentType == type);

    private static object ParseKey(string key, Type idType) => idType switch
    {
        _ when idType == typeof(Guid) => Guid.Parse(key),
        _ when idType == typeof(int) => int.Parse(key, System.Globalization.CultureInfo.InvariantCulture),
        _ when idType == typeof(long) => long.Parse(key, System.Globalization.CultureInfo.InvariantCulture),
        _ => key,
    };

    private static string KeyOf(byte[] line, string idName)
    {
        using var document = JsonDocument.Parse(line);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, idName, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : property.Value.GetRawText();
            }
        }

        throw new InvalidOperationException($"A stored row has no {idName}, so the next page cannot start after it.");
    }

    /// <summary>The elements of a JSON array, each as the bytes it has in the array and no others.</summary>
    internal static List<byte[]> SplitArray(ReadOnlySpan<byte> array)
    {
        var lines = new List<byte[]>();
        var reader = new Utf8JsonReader(array);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            return lines;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var start = (int)reader.TokenStartIndex;
            reader.Skip();
            lines.Add(array[start..(int)reader.BytesConsumed].ToArray());
        }

        return lines;
    }
}

/// <summary>A page of a source's rows, each as the JSON the store holds, and the key of the last one.</summary>
internal sealed record TenantRawPage(IReadOnlyList<byte[]> Lines, string? LastKey);

/// <summary>A conjoined document: the tenant is the partition, so a tenant's session already selects its rows.</summary>
internal sealed class ConjoinedDocumentSource<T>() : TenantRowSource(
    typeof(T).FullName!, typeof(T), TenantKey.Conjoined, "tenant id") where T : class
{
    /// <summary>The tenant's rows, on a session opened for that tenant.</summary>
    public IQueryable<T> Rows(IQuerySession tenantSession) => tenantSession.Query<T>();

    /// <summary>A conjoined row belongs to the partition of the session that writes it, so it names no other tenant.</summary>
    public override bool IsRowOf(object row, string tenantSlug) => row is T;

    public override async Task<long> CountAsync(IDocumentStore store, string tenantSlug, CancellationToken ct)
    {
        return await SumAsync(tenantSlug, async partition =>
        {
            await using var session = OpenPartition(store, partition);
            return await Rows(session).LongCountAsync(ct);
        });
    }

    public override async Task<TenantRawPage> ReadRawPageAsync(
        IDocumentStore store, string tenantSlug, string? after, int batchSize, CancellationToken ct)
    {
        await using var session = OpenPartition(store, SinglePartition(tenantSlug));
        return await RawPageAsync(store, Rows(session), after, batchSize, ct);
    }

    /// <summary>The sum of the stored size of the tenant's rows, which Postgres adds up without reading them out.</summary>
    public override async Task<long> EstimateBytesAsync(IDocumentStore store, string tenantSlug, CancellationToken ct)
    {
        await using var session = OpenPartition(store, SinglePartition(tenantSlug));
        var table = MappingOf(store, typeof(T)).TableName.QualifiedName;
        var summed = await session.QueryAsync<long>($"select coalesce(sum(pg_column_size(data)), 0)::bigint from {table} where tenant_id = ?", ct, session.TenantId);
        return summed.Single();
    }

    public override async Task<int> EraseBatchAsync(IDocumentStore store, string tenantSlug, int batchSize, CancellationToken ct)
    {
        var removed = 0;
        foreach (var partition in PartitionsOf(tenantSlug))
        {
            if (removed >= batchSize)
            {
                break;
            }

            await using var session = store.LightweightSession(partition);
            var rows = await Rows(session).Take(batchSize - removed).ToListAsync(ct);
            foreach (var row in rows)
            {
                session.Delete(row);
            }

            await session.SaveChangesAsync(ct);
            removed += rows.Count;
        }

        return removed;
    }
}

/// <summary>A single tenanted document that holds a tenant's rows beside other tenants', told apart by a filter.</summary>
/// <param name="rowsOf">The filter that selects the tenant's rows.</param>
/// <param name="idOf">The id of the tenant's one row when it is derived from the slug, or null when ids are free.</param>
internal sealed class SlugKeyedDocumentSource<T>(Func<string, Expression<Func<T, bool>>> rowsOf, Func<string, object>? idOf = null)
    : TenantRowSource(typeof(T).FullName!, typeof(T), TenantKey.Slug, KeyMembers(rowsOf)) where T : class
{
    private static readonly System.Reflection.PropertyInfo? IdProperty = typeof(T).GetProperty("Id");

    private sealed record Compiled(string Slug, Func<T, bool> Matches);

    private volatile Compiled? _compiled;

    /// <summary>The filter for a handle, compiled once and kept for the last handle asked, so a part of a million rows compiles it once.</summary>
    private Func<T, bool> MatchesFor(string tenantSlug)
    {
        if (_compiled is { } kept && string.Equals(kept.Slug, tenantSlug, StringComparison.Ordinal))
        {
            return kept.Matches;
        }

        var matches = rowsOf(tenantSlug).Compile();
        _compiled = new Compiled(tenantSlug, matches);
        return matches;
    }

    public override bool IsRowOf(object row, string tenantSlug)
    {
        if (row is not T typed || !MatchesFor(tenantSlug)(typed))
        {
            return false;
        }

        return idOf is null || (IdProperty is not null && Equals(IdProperty.GetValue(typed), DerivedIdOf(tenantSlug)));
    }

    public override object? DerivedIdOf(string tenantSlug) => idOf?.Invoke(tenantSlug);

    /// <summary>The tenant's rows. Any session works, since the table is not partitioned.</summary>
    public IQueryable<T> Rows(IQuerySession session, string tenantSlug) =>
        session.Query<T>().Where(rowsOf(tenantSlug));

    public override async Task<long> CountAsync(IDocumentStore store, string tenantSlug, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        return await Rows(session, tenantSlug).LongCountAsync(ct);
    }

    public override async Task<TenantRawPage> ReadRawPageAsync(
        IDocumentStore store, string tenantSlug, string? after, int batchSize, CancellationToken ct)
    {
        SinglePartition(tenantSlug);
        await using var session = store.QuerySession();
        return await RawPageAsync(store, Rows(session, tenantSlug), after, batchSize, ct);
    }

    public override async Task<int> EraseBatchAsync(IDocumentStore store, string tenantSlug, int batchSize, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var rows = await Rows(session, tenantSlug).Take(batchSize).ToListAsync(ct);
        foreach (var row in rows)
        {
            session.Delete(row);
        }

        await session.SaveChangesAsync(ct);
        return rows.Count;
    }

    /// <summary>The members of the document the filter reads, so the registry can say what keys it.</summary>
    private static string KeyMembers(Func<string, Expression<Func<T, bool>>> rowsOf)
    {
        var members = new MemberCollector();
        members.Visit(rowsOf("tenant").Body);
        return string.Join(", ", members.Names);
    }

    private sealed class MemberCollector : ExpressionVisitor
    {
        public List<string> Names { get; } = [];

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression is ParameterExpression && !Names.Contains(node.Member.Name))
            {
                Names.Add(node.Member.Name);
            }

            return base.VisitMember(node);
        }
    }
}

/// <summary>The event store, which is conjoined: a tenant's streams and events carry its tenant id.</summary>
internal sealed class EventStoreSource() : TenantRowSource("events", null, TenantKey.Conjoined, "tenant id")
{
    public override async Task<long> CountAsync(IDocumentStore store, string tenantSlug, CancellationToken ct)
    {
        return await SumAsync(tenantSlug, async partition =>
        {
            await using var session = OpenPartition(store, partition);
            return await session.Events.QueryAllRawEvents().LongCountAsync(ct);
        });
    }

    /// <summary>
    /// Removes events, archived ones included. The streams that held them are removed by
    /// <see cref="EventStreamsErase"/> once the events are gone, because an event names its stream.
    /// </summary>
    public override async Task<int> EraseBatchAsync(IDocumentStore store, string tenantSlug, int batchSize, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        var removed = 0;
        foreach (var partition in PartitionsOf(tenantSlug))
        {
            if (removed >= batchSize)
            {
                break;
            }

            await using var session = OpenWritePartition(store, partition);
            removed += await DeleteLimitedAsync(session, $"{schema}.mt_events", "tenant_id", partition, batchSize - removed, ct);
        }

        return removed;
    }
}

/// <summary>
/// The streams of a tenant whose events are gone. Not a counted source: a stream is a row of the event
/// store with no content of its own, and the events count already says the tenant has data there.
/// </summary>
internal static class EventStreamsErase
{
    public static async Task<int> BatchAsync(IDocumentStore store, string tenantSlug, int batchSize, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        var removed = 0;
        foreach (var partition in TenantRowSource.PartitionsOf(tenantSlug))
        {
            if (removed >= batchSize)
            {
                break;
            }

            await using var session = TenantRowSource.OpenWritePartition(store, partition);
            removed += await TenantRowSource.DeleteLimitedAsync(session, $"{schema}.mt_streams", "tenant_id", partition, batchSize - removed, ct);
        }

        return removed;
    }
}

/// <summary>A table that is not a document and holds a tenant id column of its own.</summary>
internal sealed class TenantColumnTableSource : TenantRowSource
{
    private readonly string _table;
    private readonly string _column;

    public TenantColumnTableSource(string table, string column)
        : base(table, null, TenantKey.Conjoined, column)
    {
        _table = table;
        _column = column;
    }

    public override async Task<long> CountAsync(IDocumentStore store, string tenantSlug, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        return await SumAsync(tenantSlug, async partition =>
        {
            await using var session = OpenPartition(store, partition);
            var counted = await session.QueryAsync<long>(
                $"select count(*) from {schema}.{_table} where {_column} = ?", ct, partition);
            return counted.Single();
        });
    }

    /// <summary>
    /// The rows as JSON objects keyed by the whole row's text, which is unique because the table's key is
    /// part of it. The table is a few rows a series, so ordering a tenant's rows by their text costs nothing.
    /// </summary>
    public override async Task<TenantRawPage> ReadRawPageAsync(
        IDocumentStore store, string tenantSlug, string? after, int batchSize, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        await using var session = OpenPartition(store, SinglePartition(tenantSlug));
        var from = $"from {schema}.{_table} t where {_column} = ?";
        var rows = after is null
            ? await session.QueryAsync<string>($"select to_jsonb(t)::text {from} order by 1 limit ?", ct, session.TenantId, batchSize)
            : await session.QueryAsync<string>($"select to_jsonb(t)::text {from} and to_jsonb(t)::text > ? order by 1 limit ?", ct, session.TenantId, after, batchSize);
        var lines = rows.Select(System.Text.Encoding.UTF8.GetBytes).ToList();
        return new TenantRawPage(lines, lines.Count == 0 ? null : rows[^1]);
    }

    public override async Task<int> EraseBatchAsync(IDocumentStore store, string tenantSlug, int batchSize, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        var removed = 0;
        foreach (var partition in PartitionsOf(tenantSlug))
        {
            if (removed >= batchSize)
            {
                break;
            }

            await using var session = OpenWritePartition(store, partition);
            removed += await DeleteLimitedAsync(session, $"{schema}.{_table}", _column, partition, batchSize - removed, ct);
        }

        return removed;
    }
}

/// <summary>
/// A family of tables that are not documents, share a name prefix and end in a number, and each hold a
/// tenant id column. Tables of the family that do not exist are not an error: the family may have none.
/// </summary>
/// <remarks>
/// The AI module makes one table per embedding dimension at run time, only on a database that has the
/// pgvector extension, so the table names are not known when the store is built and the mappings cannot
/// list them. The name read from the catalog is matched against <c>prefix</c> and digits before it is
/// put in a statement, so nothing else reaches the SQL text.
/// </remarks>
internal sealed class TenantColumnTableSetSource : TenantRowSource
{
    private readonly string _prefix;
    private readonly string _column;
    private readonly Regex _name;

    public TenantColumnTableSetSource(string prefix, string column)
        : base(prefix + "*", null, TenantKey.Conjoined, column)
    {
        _prefix = prefix;
        _column = column;
        _name = new Regex($"^{Regex.Escape(prefix)}[0-9]+\\z", RegexOptions.CultureInvariant);
    }

    private async Task<IReadOnlyList<string>> TablesAsync(IDocumentStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var found = await session.QueryAsync<string>(
            "select tablename::text from pg_tables where schemaname = ? and tablename like ? order by tablename",
            ct, store.Options.DatabaseSchemaName, _prefix + "%");
        return found.Where(n => _name.IsMatch(n)).ToList();
    }

    public override async Task<long> CountAsync(IDocumentStore store, string tenantSlug, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        long total = 0;
        foreach (var table in await TablesAsync(store, ct))
        {
            total += await SumAsync(tenantSlug, async partition =>
            {
                await using var session = OpenPartition(store, partition);
                var counted = await session.QueryAsync<long>(
                    $"select count(*) from {schema}.{table} where {_column} = ?", ct, partition);
                return counted.Single();
            });
        }

        return total;
    }

    public override async Task<int> EraseBatchAsync(IDocumentStore store, string tenantSlug, int batchSize, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        var removed = 0;
        foreach (var table in await TablesAsync(store, ct))
        {
            foreach (var partition in PartitionsOf(tenantSlug))
            {
                if (removed >= batchSize)
                {
                    return removed;
                }

                await using var session = OpenWritePartition(store, partition);
                removed += await DeleteLimitedAsync(session, $"{schema}.{table}", _column, partition, batchSize - removed, ct);
            }
        }

        return removed;
    }
}
