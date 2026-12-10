using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace BarakoCMS.AI;

/// <summary>
/// Gets the database ready to rank semantic search, once, in the background after the host is up, and says
/// how far it got on <see cref="VectorSearch"/>. It never stops the host and never changes the database
/// beyond this module's own table: with no pgvector it issues no <c>CREATE</c> at all.
/// </summary>
/// <remarks>
/// The steps, each safe to run again: read the extension, take an advisory lock so two nodes starting
/// together do not both build, make the table for the configured dimension and its tenant policy, copy the
/// embeddings stored as documents into it, then build the HNSW index without blocking writes. Search
/// switches to the database when the copy is done and keeps working without the index, only slower.
/// A failure at any step is logged as a warning and leaves search ranking in the application, as before.
/// </remarks>
internal sealed class VectorStartup(
    IDocumentStore store,
    IConfiguration configuration,
    IOptions<AiOptions> options,
    VectorSearch search,
    ILogger<VectorStartup> logger)
{
    /// <summary>pgvector 0.8.0 added iterative index scans, which a filtered HNSW search needs to return enough rows.</summary>
    internal static readonly Version MinimumExtensionVersion = new(0, 8, 0);

    /// <summary>The advisory lock key of the start step, the same on every node.</summary>
    internal static readonly long LockKey = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes("barakocms:ai:vector-start")));

    internal const int DefaultBatchSize = 1000;

    /// <summary>How long a node that did not get the lock waits before it asks again.</summary>
    internal TimeSpan LockRetry { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Embeddings copied in one statement. Tests make it small.</summary>
    internal int BatchSize { get; set; } = DefaultBatchSize;

    /// <summary>Runs the step. Returns when it is finished, with <see cref="VectorSearch.Settled"/> completed whatever happened.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await PrepareAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (!search.IsReady)
            {
                search.Set(VectorSearchState.Unavailable);
            }

            logger.LogWarning(ex,
                "Vector search in the database could not be prepared, so semantic search ranks in the application. "
                + "The host is not affected. It is tried again at the next start.");
        }
        finally
        {
            search.Settle();
        }
    }

    private async Task PrepareAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var extension = await ReadExtensionAsync(ct);
        if (extension is null)
        {
            search.Set(VectorSearchState.Unavailable);
            logger.LogInformation(
                "Vector search in the database is unavailable: the pgvector extension is not installed, so semantic search "
                + "ranks in the application. Nothing was created. Use the {Image} image and run the postgres-extensions job.",
                VectorExtensionCheck.Image);
            return;
        }

        var (extensionSchema, version) = extension.Value;
        if (!IsSupported(version))
        {
            search.Set(VectorSearchState.Unavailable);
            logger.LogInformation(
                "Vector search in the database is unavailable: pgvector {Version} is installed and 0.8.0 or later is needed, so semantic "
                + "search ranks in the application. A new {Image} image does not update the extension in an existing database: run ALTER EXTENSION vector UPDATE as the owner.",
                version, VectorExtensionCheck.Image);
            return;
        }

        var contentSchema = store.Options.DatabaseSchemaName;
        if (!VectorSql.IsIdentifier(extensionSchema) || !VectorSql.IsIdentifier(contentSchema))
        {
            search.Set(VectorSearchState.Unavailable);
            logger.LogWarning(
                "Vector search in the database is unavailable: the schema names {Extension} and {Content} must be lower case words "
                + "with letters, digits and underscores, so semantic search ranks in the application.", extensionSchema, contentSchema);
            return;
        }

        var sql = new VectorSql(extensionSchema, contentSchema, opts.EmbeddingDimensions);
        await using var lease = await AcquireLeaseAsync(ct);
        if (lease is null)
        {
            search.Set(VectorSearchState.Unavailable);
            logger.LogWarning("Vector search in the database is unavailable: the advisory lock sits behind a pooler that cannot hold it.");
            return;
        }

        if (!await PrepareTableAsync(sql, ct))
        {
            return;
        }

        search.Set(VectorSearchState.Converting, sql);
        logger.LogInformation(
            "Vector search in the database: copying stored embeddings of {Dimensions} dimensions into {Table}.", sql.Dimensions, sql.Table);

        var result = await BackfillAsync(sql, opts.EmbeddingModel, lease, ct);
        search.SetBackfill(result);
        if (result.OtherLength > 0)
        {
            logger.LogWarning(
                "{Count} stored embeddings do not have {Dimensions} dimensions and were left out of {Table}. If the embedding model "
                + "makes vectors of another length, set Modules:AI:EmbeddingDimensions to that length. Otherwise index the type again.",
                result.OtherLength, sql.Dimensions, sql.Table);
        }

        search.Set(VectorSearchState.Ready, sql);
        logger.LogInformation(
            "Vector search in the database is ready: {Converted} of {Scanned} stored embeddings were copied into {Table}.",
            result.Converted, result.Scanned, sql.Table);

        await BuildIndexAsync(sql, ct);
    }

    /// <summary>True for pgvector 0.8.0 and later. Compared as numbers, so 0.10.0 is later than 0.8.0.</summary>
    internal static bool IsSupported(string? extensionVersion)
    {
        if (string.IsNullOrWhiteSpace(extensionVersion))
        {
            return false;
        }

        var numeric = new string(extensionVersion.TakeWhile(c => char.IsAsciiDigit(c) || c == '.').ToArray());
        return Version.TryParse(numeric, out var parsed) && parsed >= MinimumExtensionVersion;
    }

    private async Task<(string Schema, string Version)?> ReadExtensionAsync(CancellationToken ct)
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(VectorSql.ReadExtension, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (reader.GetString(0), reader.GetString(1)) : null;
    }

    /// <summary>
    /// Takes the lock, asking again until it is free, so a node that starts while another builds waits for it and
    /// then finds the work done. Null only behind a pooler that cannot hold a session lock, when the config says to refuse.
    /// </summary>
    private async Task<AdvisoryLease?> AcquireLeaseAsync(CancellationToken ct)
    {
        var announced = false;
        while (true)
        {
            var lease = await AdvisoryLease.AcquireAsync(store, LockKey, ct);
            if (lease is not null)
            {
                if (!lease.PoolerSuspected)
                {
                    return lease;
                }

                AdvisoryLease.ReportPooler(logger, LockKey);
                if (AdvisoryLease.RefuseBehindPooler(configuration))
                {
                    await lease.DisposeAsync();
                    return null;
                }

                // Every step below can run twice, so two nodes that both build do no harm.
                return lease;
            }

            if (!announced)
            {
                logger.LogInformation("Another node is preparing vector search in the database, so this one waits for it.");
                announced = true;
            }

            await Task.Delay(LockRetry, ct);
        }
    }

    /// <summary>Makes the table, its type index and its tenant policy. False when the table has a column of another length.</summary>
    private async Task<bool> PrepareTableAsync(VectorSql sql, CancellationToken ct)
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);

        await ExecuteAsync(connection, sql.CreateTable, ct);
        var length = await ReadColumnLengthAsync(connection, sql, ct);
        if (length != sql.Dimensions)
        {
            search.Set(VectorSearchState.DimensionMismatch);
            logger.LogWarning(
                "Vector search in the database is off for {Table}: its embedding column holds {Length} dimensions and the table is "
                + "named for {Dimensions}. The table is left as it is and semantic search ranks in the application.",
                sql.Table, length, sql.Dimensions);
            return false;
        }

        await ExecuteAsync(connection, sql.CreateTypeIndex, ct);
        await ExecuteAsync(connection, sql.SyncTenantPolicy, ct);
        return true;
    }

    private static async Task<int?> ReadColumnLengthAsync(NpgsqlConnection connection, VectorSql sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(VectorSql.ReadColumnLength, connection);
        command.Parameters.AddWithValue("table", sql.Table);
        var length = await command.ExecuteScalarAsync(ct);
        return length is null or DBNull ? null : Convert.ToInt32(length, CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string statement, CancellationToken ct)
    {
        // A first index build over many rows can run past the default 30 seconds.
        await using var command = new NpgsqlCommand(statement, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Copies the stored embeddings of this length into the table, a tenant at a time and a batch at a time, each
    /// batch a statement of its own, so the work can stop and start again and holds no long transaction. A row
    /// already there is replaced only by a newer document.
    /// </summary>
    private async Task<BackfillResult> BackfillAsync(VectorSql sql, string model, AdvisoryLease lease, CancellationToken ct)
    {
        await using (var connection = store.Storage.Database.CreateConnection())
        {
            await connection.OpenAsync(ct);
            await using var exists = new NpgsqlCommand(sql.DocumentsExist, connection);
            if (await exists.ExecuteScalarAsync(ct) is not true)
            {
                return BackfillResult.None;
            }
        }

        var total = BackfillResult.None;
        foreach (var tenant in await TenantPartitions.ListAsync(store, configuration, sql.DocumentTenants, ct))
        {
            if (!await lease.IsHeldAsync(ct))
            {
                throw new InvalidOperationException("The advisory lock was lost while embeddings were being copied.");
            }

            total = total.Add(await BackfillTenantAsync(sql, model, tenant, ct));
        }

        return total;
    }

    private async Task<BackfillResult> BackfillTenantAsync(VectorSql sql, string model, string tenant, CancellationToken ct)
    {
        var total = BackfillResult.None;
        var cursor = Guid.Empty.ToString("D");
        while (true)
        {
            // A session per batch, opened for the tenant, so a database that enforces the tenant filter has it set.
            await using var session = store.LightweightSession(tenant);
            await session.BeginTransactionAsync(ct);
            var row = (await session.AdvancedSql.QueryAsync<string>(
                sql.BackfillBatch, ct, session.TenantId, cursor, (long)BatchSize, session.TenantId, model)).Single();

            // The save commits the transaction. A session commits only work it has queued, so a no-op is queued.
            session.QueueSqlCommand("select 1");
            await session.SaveChangesAsync(ct);

            var parts = row.Split('|');
            var scanned = long.Parse(parts[1], CultureInfo.InvariantCulture);
            total = total.Add(new BackfillResult(
                scanned, long.Parse(parts[2], CultureInfo.InvariantCulture), long.Parse(parts[3], CultureInfo.InvariantCulture), 1));

            if (scanned < BatchSize)
            {
                return total;
            }

            cursor = parts[0];
        }
    }

    /// <summary>
    /// Builds the HNSW index without blocking writes, dropping one an interrupted build left invalid. A failure
    /// is a warning: search is exact without the index, so it is slower and not wrong.
    /// </summary>
    private async Task BuildIndexAsync(VectorSql sql, CancellationToken ct)
    {
        try
        {
            await using var connection = store.Storage.Database.CreateConnection();
            await connection.OpenAsync(ct);

            await using (var check = new NpgsqlCommand(VectorSql.ReadIndexValid, connection))
            {
                check.Parameters.AddWithValue("schema", sql.Schema);
                check.Parameters.AddWithValue("name", sql.HnswIndexName);
                if (await check.ExecuteScalarAsync(ct) is false)
                {
                    logger.LogInformation("The HNSW index {Index} was left invalid by an interrupted build, so it is built again.", sql.HnswIndexName);
                    await ExecuteAsync(connection, sql.DropHnswIndex, ct);
                }
            }

            await ExecuteAsync(connection, sql.CreateHnswIndex, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "The HNSW index on {Table} could not be built. Search is exact without it, only slower on a large type. "
                + "It is tried again at the next start.", sql.Table);
        }
    }
}
