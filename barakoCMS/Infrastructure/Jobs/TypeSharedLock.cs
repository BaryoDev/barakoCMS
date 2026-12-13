using Marten;
using Npgsql;

namespace barakoCMS.Infrastructure.Jobs;

/// <summary>
/// The type's lock, shared, held on a connection of its own until this is disposed.
/// </summary>
/// <remarks>
/// The same lock <see cref="FieldChanges.LockTypeSharedAsync"/> takes, so a change to the type waits
/// for the holder and the holder waits for a change that is starting. It is not the session's
/// transaction, because a writer that saves once per entry and skips some entries never ends a
/// session transaction on the skipped ones: the lock would stay held through them until the next
/// save. Here the holder says when the lock goes, so it covers one entry's read and write and
/// nothing between entries. Take it, read the type, write, save, then dispose.
/// </remarks>
internal sealed class TypeSharedLock : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;
    private readonly ILogger _logger;

    private TypeSharedLock(NpgsqlConnection connection, NpgsqlTransaction transaction, ILogger logger)
    {
        _connection = connection;
        _transaction = transaction;
        _logger = logger;
    }

    /// <summary>Waits for a change that holds the type's lock, then holds it shared.</summary>
    public static async Task<TypeSharedLock> TakeAsync(
        IDocumentStore store, string tenantId, string contentType, ILogger logger, CancellationToken ct)
    {
        var connection = store.Storage.Database.CreateConnection();

        try
        {
            await connection.OpenAsync(ct);
            var transaction = await connection.BeginTransactionAsync(ct);

            await using var take = connection.CreateCommand();
            take.Transaction = transaction;
            take.CommandText = "select 1 from pg_advisory_xact_lock_shared(hashtextextended(@name, 0))";
            take.Parameters.AddWithValue("name", FieldChanges.TypeLockKey(tenantId, contentType));
            await take.ExecuteScalarAsync(ct);

            return new TypeSharedLock(connection, transaction, logger);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <remarks>Never throws: the write this lock covered is already committed or refused.</remarks>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A type lock was not released cleanly; its connection is closed instead");
        }

        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
