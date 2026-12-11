using Marten;
using Npgsql;

namespace barakoCMS.Infrastructure.Retention;

/// <summary>
/// A <see cref="RetentionDeclaration{T}"/> over a table partitioned by day, which gives up whole
/// partitions that are past retention and deletes rows only where a dropped partition cannot reach.
/// </summary>
/// <remarks>
/// <para>
/// A partition is dropped only when its last day is past the cutoff of every tenant that has a row
/// in it (see <see cref="PartitionDropper"/>). Where the window is one number for everyone, a row is
/// therefore kept at least its window and up to one day longer, never shorter.
/// </para>
/// <para>
/// The row delete changes only for the tenants whose window is the longest one this pass knows. Their
/// rows leave with their partition, so deleting them one by one first would save nothing. The rows
/// no partition holds, the ones in the DEFAULT partition, are still deleted by row, with the same
/// cutoff. A tenant with a shorter window is deleted by row as before, in every partition. When the
/// table is not partitioned, any tenant keeps its rows forever, or the drop pass was partial (see
/// <see cref="PartitionDropResult.IsComplete"/>), every tenant is deleted by row as the wrapped
/// declaration does it, so retention never waits on a drop that did not happen.
/// </para>
/// <para>
/// <c>DueWhen</c> of the wrapped declaration has to mean exactly "the partition column is before the
/// cutoff", because the DEFAULT partition is deleted from with that statement and not with the
/// expression.
/// </para>
/// </remarks>
internal sealed class PartitionedRetentionDeclaration<T>(
    RetentionDeclaration<T> inner, PartitionedTable table, PartitionDropper dropper) : RetentionDeclaration, IPartitionDropping
    where T : notnull
{
    private Func<CancellationToken, Task<bool>>? _isHeld;

    /// <summary>The longest window of this pass, set by a drop pass that ran on a partitioned table.</summary>
    private TimeSpan? _longestWindow;

    public override string Name => inner.Name;

    public override void BindLease(Func<CancellationToken, Task<bool>> isHeld)
    {
        _isHeld = isHeld;
        inner.BindLease(isHeld);
    }

    public override Task<bool> HasRowsAsync(IQuerySession session, CancellationToken ct) => inner.HasRowsAsync(session, ct);

    public async Task<PartitionDropResult> DropEligibleAsync(
        IDocumentStore store, IReadOnlyList<string> tenantIds, DateTimeOffset nowUtc, CancellationToken ct)
    {
        _longestWindow = null;

        // A tenant that keeps its rows forever, or no tenant to ask, means no window is known to be past.
        var windows = tenantIds.Select(inner.WindowOf).ToList();
        if (windows.Count == 0 || windows.Any(w => w is null || w.Value <= TimeSpan.Zero))
        {
            return PartitionDropResult.NotEngaged;
        }

        var longest = windows.Max()!.Value;
        var request = new PartitionDropRequest(
            nowUtc - longest,
            DateOnly.FromDateTime(nowUtc.UtcDateTime),
            tenant => inner.WindowOf(tenant) is { } window && window > TimeSpan.Zero ? nowUtc - window : null);

        var result = await dropper.RunAsync(store, request, _isHeld, ct);
        // Only a complete pass leaves nothing past retention behind. After a partial one (a lock that
        // timed out, a bound reached, a failed drop, a partition kept, a lost lease, an unread child) rows past
        // retention sit in partitions that are still there, so the row delete runs for every tenant.
        if (result.IsComplete)
        {
            _longestWindow = longest;
        }

        return result;
    }

    public override async Task<int> SweepAsync(
        IDocumentSession session, string tenantId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (_longestWindow is { } longest && inner.WindowOf(tenantId) == longest)
        {
            return await DeleteFromDefaultPartitionAsync(session, tenantId, nowUtc - longest, ct);
        }

        return await inner.SweepAsync(session, tenantId, nowUtc, ct);
    }

    /// <summary>
    /// Deletes the tenant's rows older than the cutoff from the DEFAULT partition, in a transaction
    /// that sets the tenant the way a session does, so the tenant filter holds when the database
    /// enforces it. A table without a DEFAULT partition has none.
    /// </summary>
    private async Task<int> DeleteFromDefaultPartitionAsync(
        IDocumentSession session, string tenantId, DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var connection = session.DocumentStore.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await using (var set = new NpgsqlCommand("select set_config('app.tenant_id', @tenant, true)", connection, transaction))
        {
            set.Parameters.AddWithValue("tenant", tenantId);
            await set.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await using var delete = new NpgsqlCommand(
                $"with gone as (delete from {table.QualifiedDefault} where tenant_id = @tenant and {table.Column} < @cutoff returning 1) "
                + "select count(*) from gone", connection, transaction);
            delete.Parameters.AddWithValue("tenant", tenantId);
            delete.Parameters.AddWithValue("cutoff", cutoff);
            var removed = Convert.ToInt32(await delete.ExecuteScalarAsync(ct));
            await transaction.CommitAsync(ct);
            return removed;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return 0;
        }
    }
}
