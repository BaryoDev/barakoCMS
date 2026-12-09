using Marten;
using barakoCMS.Models;

namespace barakoCMS.Features.Settings.Email;

/// <summary>
/// A transaction-scoped lock on one <see cref="EmailSettings"/> row, taken before the row is read
/// and held until the save commits.
/// </summary>
/// <remarks>
/// A save of the host row or of a tenant's row loads the document, changes the fields it was given
/// and stores the whole document back. Two saves of different fields that both loaded before either
/// stored would each write back the other's old value, so the later one erases the earlier one's
/// change. The lock makes the second save load after the first has committed. It is an advisory
/// lock, like the tenant settings row and the CDN purge row, so no version column is needed and a
/// writer that stores a fresh instance still works. Every writer that changes the row takes it: the
/// host save, a tenant's save through either route, and the secret re-wrap pass.
/// </remarks>
internal static class EmailSettingsLock
{
    /// <summary>Starts the session's transaction and takes the lock of the row with this id.</summary>
    internal static async Task TakeAsync(IDocumentSession session, Guid rowId, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, Key(rowId));
    }

    internal static string Key(Guid rowId) => $"barakocms:email-settings:{rowId}";

    /// <summary>Tests only: runs after a save has read the row under the lock, before it stores anything.</summary>
    internal static Func<Guid, CancellationToken, Task>? AfterRead { get; set; }

    internal static Task AfterReadAsync(Guid rowId, CancellationToken ct) =>
        AfterRead is { } hook ? hook(rowId, ct) : Task.CompletedTask;
}
