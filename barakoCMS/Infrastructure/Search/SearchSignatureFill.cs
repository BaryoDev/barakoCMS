using System.Collections;
using barakoCMS.Core.Search;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Models;
using Marten;
using Npgsql;
using NpgsqlTypes;

namespace barakoCMS.Infrastructure.Search;

/// <summary>
/// Signs the signature rows that have no signature, or one of an older text or version. It never adds
/// a row, so an entry erased while it runs stays gone, and it writes each row in its own transaction,
/// so a stopped run keeps what it did.
/// </summary>
internal static class SearchSignatureFill
{
    private const int Batch = 500;

    internal sealed record Counts(string Partition, long Entries, long Unsigned, long Stale);

    /// <summary>The signature of a search text, and the md5 the triggers keep for that text.</summary>
    internal static (BitArray Sig, Guid? Md5) ValuesFor(string? text) =>
        (SearchSignature.Sign(text), text is null ? null : SearchSignature.TextMd5(text));

    /// <summary>
    /// Writes one row's signature, and only while the row still holds the text it was made from. The
    /// command and the save listener both write through this statement, each with its own parameters.
    /// </summary>
    internal static string SignSql(string schema, string sig, string md5, string version, string tenant, string id) =>
        $"UPDATE {schema}.{SearchSignatures.Table} SET sig = {sig}, sig_md5 = {md5}, sig_version = {version} "
        + $"WHERE tenant_id = {tenant} AND id = {id} AND text_md5 IS NOT DISTINCT FROM {md5}";

    /// <summary>
    /// The partitions to visit. With the tenant wall on no query sees across tenants, so they come from
    /// the tenant registry. Otherwise the rows name them.
    /// </summary>
    public static async Task<IReadOnlyList<string>> PartitionsAsync(
        IDocumentStore store, bool enforced, CancellationToken ct)
    {
        if (!enforced)
        {
            return await TenantPartitions.FromRowsAsync(
                store,
                $"select distinct tenant_id from {store.Options.DatabaseSchemaName}.{SearchSignatures.Table} order by 1",
                ct,
                commandTimeout: 0);
        }

        await using var session = store.QuerySession();
        var slugs = (await session.Query<Tenant>().ToListAsync(ct)).Select(t => t.Slug);
        return slugs
            .Prepend(Tenant.DefaultSlug)
            .Where(slug => !string.IsNullOrWhiteSpace(slug))
            .SelectMany(TenantRowSource.PartitionsOf)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Signs what waits in one partition and returns how many rows it wrote.</summary>
    public static async Task<long> FillAsync(IDocumentStore store, string partition, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        await using var connection = await OpenAsync(store, partition, ct);
        // Losing the last commits in a crash only leaves rows the next run signs again.
        await using (var relaxed = new NpgsqlCommand("set synchronous_commit = off", connection))
        {
            await relaxed.ExecuteNonQueryAsync(ct);
        }

        long signed = 0;
        Guid? after = null;
        while (true)
        {
            var batch = await WaitingAsync(connection, schema, partition, after, ct);
            if (batch.Count == 0)
            {
                return signed;
            }

            foreach (var (id, text) in batch)
            {
                signed += await SignAsync(connection, schema, partition, id, text, ct);
            }

            after = batch[^1].Id;
        }
    }

    public static async Task<Counts> CountAsync(IDocumentStore store, string partition, CancellationToken ct)
    {
        await using var connection = await OpenAsync(store, partition, ct);
        await using var command = new NpgsqlCommand(
            "select count(*), count(*) filter (where sig_version is null), count(*) filter (where "
            + "sig_version is not null and (sig_version <> @version or sig_md5 is distinct from text_md5)) "
            + $"from {store.Options.DatabaseSchemaName}.{SearchSignatures.Table} where tenant_id = @tenant",
            connection)
        {
            CommandTimeout = 0,
        };
        command.Parameters.AddWithValue("version", SearchSignature.Version);
        command.Parameters.AddWithValue("tenant", partition);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new Counts(partition, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>A connection the tenant policy lets read and write that partition.</summary>
    private static async Task<NpgsqlConnection> OpenAsync(IDocumentStore store, string partition, CancellationToken ct)
    {
        var connection = store.Storage.Database.CreateConnection();
        try
        {
            await connection.OpenAsync(ct);
            await using var scope = new NpgsqlCommand("select set_config('app.tenant_id', @tenant, false)", connection);
            scope.Parameters.AddWithValue("tenant", partition);
            await scope.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<List<(Guid Id, string? Text)>> WaitingAsync(
        NpgsqlConnection connection, string schema, string partition, Guid? after, CancellationToken ct)
    {
        // Content first in FROM, the order a TRUNCATE locks the two tables in, so the two cannot deadlock.
        await using var command = new NpgsqlCommand(
            $"select s.id, c.data ->> 'SearchText' from {schema}.mt_doc_contents c "
            + $"join {schema}.{SearchSignatures.Table} s on s.tenant_id = c.tenant_id and s.id = c.id "
            + "where s.tenant_id = @tenant and c.tenant_id = @tenant and (@after::uuid is null or s.id > @after) "
            + "and (s.sig_version is distinct from @version or s.sig_md5 is distinct from s.text_md5) "
            + "order by s.id limit @batch",
            connection)
        {
            // Only the operator's command reads this, and on a large table it takes what it takes.
            CommandTimeout = 0,
        };
        command.Parameters.AddWithValue("tenant", partition);
        command.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
        command.Parameters.AddWithValue("version", SearchSignature.Version);
        command.Parameters.AddWithValue("batch", Batch);

        var rows = new List<(Guid, string?)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add((reader.GetGuid(0), await reader.IsDBNullAsync(1, ct) ? null : reader.GetString(1)));
        }

        return rows;
    }

    /// <summary>
    /// Writes nothing when the row's text changed since it was read, or the row is gone. The next run
    /// picks a changed one up.
    /// </summary>
    private static async Task<int> SignAsync(
        NpgsqlConnection connection, string schema, string partition, Guid id, string? text, CancellationToken ct)
    {
        var (sig, md5) = ValuesFor(text);
        await using var command = new NpgsqlCommand(
            SignSql(schema, "@sig", "@md5", "@version", "@tenant", "@id"), connection);
        command.Parameters.Add(new NpgsqlParameter("sig", NpgsqlDbType.Bit) { Value = sig });
        command.Parameters.Add(new NpgsqlParameter("md5", NpgsqlDbType.Uuid) { Value = (object?)md5 ?? DBNull.Value });
        command.Parameters.AddWithValue("version", SearchSignature.Version);
        command.Parameters.AddWithValue("tenant", partition);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteNonQueryAsync(ct);
    }
}
