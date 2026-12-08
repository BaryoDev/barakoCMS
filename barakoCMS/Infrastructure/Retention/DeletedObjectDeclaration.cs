using System.Linq.Expressions;
using Marten;

namespace barakoCMS.Infrastructure.Retention;

/// <summary>
/// What a soft-deleted admin object type keeps, and how it is erased once its window has passed.
/// Unlike <see cref="RetentionDeclaration{T}"/> it does not delete by predicate: each object goes
/// through the erase path its route uses, so a connector's secrets and the audit row go with it.
/// </summary>
/// <remarks>
/// One object, one session, one transaction. The session takes the same lock a restore and an erase
/// route take, reads the object again, and erases it only if it is still deleted and still past the
/// window. A restore that committed first leaves a live object, which is skipped, and one that
/// waits for the lock reads what the erase left. A failure on one object is logged and the next is
/// tried, so one bad row does not hold up the rest of its tenant, and an exception never leaves this
/// declaration, so one tenant failing does not stop the others.
/// </remarks>
internal sealed class DeletedObjectDeclaration<T>(
    IDocumentStore store,
    ILogger logger,
    string name,
    Func<string, TimeSpan?> windowFor,
    int batchSize,
    Expression<Func<T, bool>> isDeleted,
    Func<DateTime, Expression<Func<T, bool>>> deletedBefore,
    Expression<Func<T, DateTime?>> deletedAt,
    Func<T, Guid> idOf,
    Func<IDocumentSession, T, CancellationToken, Task> takeLockAsync,
    Func<IDocumentSession, string, T, CancellationToken, Task> eraseAsync) : RetentionDeclaration
    where T : notnull
{
    public override string Name { get; } = name;

    public override Task<bool> HasRowsAsync(IQuerySession session, CancellationToken ct) =>
        session.Query<T>().AnyAsync(isDeleted, ct);

    public override async Task<int> SweepAsync(
        IDocumentSession session, string tenantId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var window = windowFor(tenantId);
        if (window is null || window.Value <= TimeSpan.Zero) return 0;

        var due = deletedBefore((nowUtc - window.Value).UtcDateTime);

        IReadOnlyList<T> batch;
        try
        {
            // Oldest first and bounded, so a tenant with thousands of deleted objects is worked down
            // a batch at a time over several passes rather than holding the sweep.
            batch = await session.Query<T>().Where(due).OrderBy(deletedAt).Take(batchSize).ToListAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not list deleted {Name} past their window in tenant {Tenant}", Name, tenantId);
            return 0;
        }

        var stillDue = due.Compile();
        var erased = 0;
        foreach (var candidate in batch)
        {
            if (await TryEraseAsync(tenantId, candidate, stillDue, ct)) erased++;
        }

        if (erased > 0)
        {
            logger.LogInformation("Deleted object retention erased {Count} {Name} in tenant {Tenant}", erased, Name, tenantId);
        }

        return erased;
    }

    private async Task<bool> TryEraseAsync(string tenantId, T candidate, Func<T, bool> stillDue, CancellationToken ct)
    {
        try
        {
            await using var work = store.LightweightSession(tenantId);
            await takeLockAsync(work, candidate, ct);

            // Read again under the lock. A restore that ran since the list was read has cleared the
            // mark, and the object is live: it is not touched.
            var current = await work.LoadAsync<T>(idOf(candidate), ct);
            if (current is null || !stillDue(current)) return false;

            await eraseAsync(work, tenantId, current, ct);
            await work.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not erase a deleted {Name} object in tenant {Tenant}; the next pass tries again", Name, tenantId);
            return false;
        }
    }
}
