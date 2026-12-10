using Marten;
using barakoCMS.Features.Settings.Email;

namespace BarakoCMS.Tests;

/// <summary>
/// Asks Postgres how many sessions are queued for the lock of one mail settings row, so a test can
/// tell that a save is waiting on it without sleeping for a guessed time.
/// </summary>
internal static class EmailRowLockProbe
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>Sessions waiting for the row's lock right now.</summary>
    public static async Task<long> QueuedAsync(IDocumentStore store, Guid rowId, CancellationToken ct)
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var count = connection.CreateCommand();
        count.CommandText = """
            select count(*) from pg_locks
            where locktype = 'advisory' and objsubid = 1 and granted = false
              and database = (select oid from pg_database where datname = current_database())
              and classid = ((hashtextextended(@name, 0) >> 32) & 4294967295)::oid
              and objid = (hashtextextended(@name, 0) & 4294967295)::oid
            """;
        count.Parameters.AddWithValue("name", EmailSettingsLock.Key(rowId));
        return (long)(await count.ExecuteScalarAsync(ct))!;
    }

    /// <summary>
    /// Polls until at least <paramref name="waiters"/> sessions are queued, and returns true. Returns
    /// false as soon as <paramref name="finished"/> completes first, which is a save that did not wait.
    /// Throws when neither happens within the limit.
    /// </summary>
    public static async Task<bool> WaitForQueuedAsync(
        IDocumentStore store, Guid rowId, int waiters, Task finished, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        while (await QueuedAsync(store, rowId, limit.Token) < waiters)
        {
            if (finished.IsCompleted) return false;
            await Task.Delay(25, limit.Token);
        }

        return true;
    }
}
