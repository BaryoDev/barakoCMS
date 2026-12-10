using System.Globalization;
using barakoCMS.Models;
using Marten;

namespace BarakoCMS.AI;

/// <summary>One ranked entry: its id and the cosine distance from the query, nearest first.</summary>
internal readonly record struct VectorHit(Guid Id, double Distance)
{
    /// <summary>1 for the same direction and 0 for a right angle, rounded as the response shows it.</summary>
    public double Score => Math.Round(1 - Distance, 4);
}

/// <summary>
/// Reads and writes the vectors table through a session, so the session's tenant is on the connection when
/// the database enforces it, and every statement still names its tenant.
/// </summary>
internal static class VectorQuery
{
    /// <summary>The setting that keeps an HNSW scan going until the <c>LIMIT</c> is filled, in pgvector 0.8.0 and later.</summary>
    internal const string IterativeScanSetting = "hnsw.iterative_scan";

    internal const string IterativeScanMode = "strict_order";

    /// <summary>False for a vector pgvector would refuse, so the caller does not send one: it has no length or a value that is not a number.</summary>
    public static bool IsUsable(float[] vector) => vector.Length > 0 && vector.All(float.IsFinite);

    /// <summary>
    /// The nearest entries of one type for the session's tenant, at most <paramref name="limit"/> of them, in one
    /// statement. Only entries that are Published and Public now, of the same type, and stored under the
    /// same model. <c>onlyIds</c>, when set, narrows it to those entries, which is how a <c>filter[...]</c> applies.
    /// </summary>
    public static async Task<List<VectorHit>> RankAsync(
        IDocumentSession session, VectorSql sql, string type, string model, float[] query, int limit,
        IReadOnlyCollection<Guid>? onlyIds, CancellationToken ct)
    {
        // Transaction local, so it ends with this read and no other request on a pooled connection sees it.
        // The transaction is the session's own, which is also what keeps both statements on one connection.
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select count(*)::int from (select set_config(?, ?, true)) s", ct, IterativeScanSetting, IterativeScanMode);

        var rows = await session.AdvancedSql.QueryAsync<string>(
            sql.Search(onlyIds is not null), ct, SearchArguments(session.TenantId, type, model, query, limit, onlyIds));
        return rows.Select(ParseHit).ToList();
    }

    /// <summary>The parameters of <see cref="VectorSql.Search"/>, in the order its placeholders take them.</summary>
    internal static object[] SearchArguments(
        string tenant, string type, string model, float[] query, int limit, IReadOnlyCollection<Guid>? onlyIds)
    {
        var vector = VectorSql.FormatVector(query);
        var arguments = new List<object>
        {
            vector, tenant, type, model,
            (int)ContentStatus.Published, (int)SensitivityLevel.Public,
        };
        if (onlyIds is not null)
        {
            arguments.Add(VectorSql.FormatIds(onlyIds));
        }

        arguments.Add(vector);
        arguments.Add(VectorSql.MaxDistance);
        arguments.Add(vector);
        arguments.Add((long)limit);
        return [.. arguments];
    }

    private static VectorHit ParseHit(string row)
    {
        var parts = row.Split('|');
        return new VectorHit(Guid.Parse(parts[0]), double.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// True when nothing came back because the table has no vector for the tenant, type and model while the
    /// stored embeddings do hold some: the index was built with another length or model, so it has to be built
    /// again. A type that was never indexed, or one with no match, answers false.
    /// </summary>
    public static async Task<bool> NeedsReindexAsync(
        IQuerySession session, VectorSql sql, string type, string model, CancellationToken ct)
    {
        var tenant = session.TenantId;
        var row = (await session.AdvancedSql.QueryAsync<string>(sql.HoldsVectors, ct, tenant, type, model, tenant, type)).Single();
        return row == "0,1";
    }

    /// <summary>Queues the write of one entry's vector in the session's own save, so it commits with the embedding document.</summary>
    public static void QueueWrite(IDocumentSession session, VectorSql sql, Guid id, string type, string model, float[] vector) =>
        session.QueueSqlCommand(sql.Upsert, session.TenantId, id.ToString("D", CultureInfo.InvariantCulture), type, model, VectorSql.FormatVector(vector));
}
