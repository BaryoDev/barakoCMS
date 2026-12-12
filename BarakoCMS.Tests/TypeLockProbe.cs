using barakoCMS.Infrastructure.Jobs;
using Marten;

namespace BarakoCMS.Tests;

/// <summary>
/// Reads pg_locks for a content type's lock, so a test can tell that a writer is queued behind a
/// session that holds the exclusive lock, as a field change that is starting does.
/// </summary>
internal static class TypeLockProbe
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>How many sessions hold, or are queued for, the type's lock in a mode that matches.</summary>
    public static async Task<long> LocksAsync(
        IDocumentStore store, string tenantId, string type, bool granted, CancellationToken ct, string mode = "%")
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var count = connection.CreateCommand();

        // A bigint advisory key is stored as its high half in classid and its low half in objid.
        count.CommandText = """
            select count(*) from pg_locks
            where locktype = 'advisory' and objsubid = 1 and granted = @granted and mode like @mode
              and classid = ((hashtextextended(@name, 0) >> 32) & 4294967295)::oid
              and objid = (hashtextextended(@name, 0) & 4294967295)::oid
            """;
        count.Parameters.AddWithValue("granted", granted);
        count.Parameters.AddWithValue("mode", mode);
        count.Parameters.AddWithValue("name", FieldChanges.TypeLockKey(tenantId, type));
        return (long)(await count.ExecuteScalarAsync(ct))!;
    }

    /// <summary>
    /// Returns true once a session is queued for the type's shared lock, or false at once when
    /// <paramref name="run"/> ended first, which is a writer that never waited. The one wait is a
    /// bounded poll of pg_locks. Only a shared ask counts, so a writer that asks for the exclusive
    /// lock does not pass.
    /// </summary>
    public static async Task<bool> QueuedBeforeAsync(
        IDocumentStore store, string tenantId, string type, Task run, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        while (await LocksAsync(store, tenantId, type, granted: false, limit.Token, mode: "ShareLock") < 1)
        {
            if (run.IsCompleted)
            {
                return false;
            }

            limit.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        return true;
    }
}
