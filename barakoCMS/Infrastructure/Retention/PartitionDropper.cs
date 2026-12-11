using System.Globalization;
using barakoCMS.Infrastructure.Partitioning;
using Marten;
using Npgsql;

namespace barakoCMS.Infrastructure.Retention;

/// <summary>
/// What a drop pass may drop: the cutoff every row in a dropped partition must be older than, the
/// day the pass runs on, and the cutoff of each tenant.
/// </summary>
/// <param name="Cutoff">Now minus the longest window of any tenant the pass knows.</param>
/// <param name="Today">The UTC day the pass runs on.</param>
/// <param name="CutoffFor">A tenant's own cutoff, or null when the tenant keeps its rows forever.</param>
internal sealed record PartitionDropRequest(DateTimeOffset Cutoff, DateOnly Today, Func<string, DateTimeOffset?> CutoffFor);

/// <summary>
/// Detaches and drops the day partitions of one table that are wholly past retention. Every
/// identifier in a statement comes from <see cref="PartitionedTable"/>, which builds it from a
/// constant name and a <see cref="DateOnly"/> and quotes it. No tenant, row or setting text is in a
/// statement.
/// </summary>
/// <remarks>
/// Which partitions. A partition is dropped only when all of these hold: its name is a day partition
/// of the table, it is not the DEFAULT partition, its day is older than the newest windows the
/// creator keeps current, and the day after it ends is not later than the cutoff of every tenant that
/// has a row in it. The last rule is why a row is kept up to one window longer than its tenant's
/// setting, never shorter.
///
/// How. With a DEFAULT partition on the table, which Marten keeps and the owner chose to keep,
/// PostgreSQL refuses DETACH CONCURRENTLY (55000). The detach and the drop then run in one
/// transaction under <see cref="LockTimeout"/>, so they happen together or not at all, and a lock
/// that cannot be had leaves the partition in place for the next pass. Without a DEFAULT partition
/// the detach is CONCURRENTLY, which does not block readers or writers. A cancelled one leaves the
/// partition marked as pending a detach, PostgreSQL then refuses any other detach or attach on the
/// table, and the next pass finishes it before anything else.
///
/// Tenants. The tenants with rows in a partition are read after the partition is detached and still
/// inside the transaction (concurrent mode: before the detach), by a skip scan over the key's tenant
/// prefix, so a day of rows is not scanned. A tenant that is not past its window keeps the
/// partition. With the tenant filter enforced by the database a partition cannot be read without
/// naming a tenant, so the check is left out and the registry list the pass was given decides.
/// </remarks>
internal sealed class PartitionDropper(PartitionedTable table, TimeSpan? detachTimeout = null)
{
    /// <summary>
    /// The most partitions one pass drops, oldest first. A pass that stops at it is partial: the rest
    /// wait for the next hourly pass, and the row delete removes their expired rows in the meantime,
    /// as it does with partitioning off. No pass holds the table's lock more than this many times.
    /// </summary>
    public const int MaxWindowsPerPass = 10;

    /// <summary>
    /// How long a detach or a drop waits for the table's lock, set on the connection that runs it.
    /// The wait queues every reader of the table behind it, so it is short, and the same two seconds
    /// the creator of the partitions waits.
    /// </summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long a concurrent detach runs before it is cancelled and left for the next pass.</summary>
    public static readonly TimeSpan DefaultDetachTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Days before today a partition is never dropped, the days the creator keeps current.</summary>
    public const int NewestKeptDays = WebhookDeliveryPartitioning.WindowsBehind;

    private readonly TimeSpan _detachTimeout = detachTimeout ?? DefaultDetachTimeout;

    private enum Outcome { Dropped, Retained, Gone, LockTimedOut, Interrupted }

    private sealed record Child(string Name, DateOnly Day, bool Pending, bool IsDefault);

    private sealed record State(bool Partitioned, bool RowSecurityForced, bool HasDefault);

    /// <summary>Whether a day partition may be dropped at all, given the cutoff and today.</summary>
    internal static bool IsDroppable(DateOnly day, PartitionDropRequest request)
    {
        if (day >= request.Today.AddDays(-NewestKeptDays))
        {
            return false;
        }

        return EndOf(day) <= request.Cutoff;
    }

    internal static DateTimeOffset EndOf(DateOnly day) =>
        new(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public async Task<PartitionDropResult> RunAsync(
        IDocumentStore store, PartitionDropRequest request, Func<CancellationToken, Task<bool>>? isHeld, CancellationToken ct)
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);

        var state = await ReadStateAsync(connection, ct);
        if (!state.Partitioned)
        {
            return PartitionDropResult.NotEngaged;
        }

        // A pending detach comes first: PostgreSQL refuses every other detach on the table until it is finished.
        var pastCutoff = (await ChildrenAsync(connection, ct))
            .Where(c => !c.IsDefault && EndOf(c.Day) <= request.Cutoff)
            .ToList();
        var due = pastCutoff
            .Where(c => IsDroppable(c.Day, request))
            .OrderByDescending(c => c.Pending).ThenBy(c => c.Day)
            .ToList();

        var taken = due.Take(MaxWindowsPerPass).ToList();
        var dropped = new List<string>();
        var retained = pastCutoff.Count - due.Count;
        var interrupted = 0;
        var timedOut = false;
        var leaseLost = false;

        foreach (var child in taken)
        {
            if (isHeld is not null && !await isHeld(ct))
            {
                leaseLost = true;
                break;
            }

            var outcome = await DropAsync(connection, child, state, request, ct);
            if (outcome == Outcome.Dropped)
            {
                dropped.Add(child.Name);
            }
            else if (outcome == Outcome.Retained)
            {
                retained++;
            }
            else if (outcome == Outcome.Interrupted)
            {
                // PostgreSQL refuses another detach while one is pending, so the pass ends here.
                interrupted++;
                break;
            }
            else if (outcome == Outcome.LockTimedOut)
            {
                timedOut = true;
                break;
            }
        }

        return new PartitionDropResult(true, dropped, retained, due.Count - taken.Count, timedOut, interrupted, leaseLost);
    }

    private async Task<State> ReadStateAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select c.relkind::text = 'p', c.relforcerowsecurity,
                   exists (select 1 from pg_inherits i join pg_class d on d.oid = i.inhrelid
                           where i.inhparent = c.oid and pg_get_expr(d.relpartbound, d.oid) = 'DEFAULT')
            from pg_class c where c.oid = to_regclass(@parent)
            """, connection);
        command.Parameters.AddWithValue("parent", $"{table.Schema}.{table.Name}");
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new State(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2))
            : new State(false, false, false);
    }

    private async Task<List<Child>> ChildrenAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select d.relname, i.inhdetachpending, coalesce(pg_get_expr(d.relpartbound, d.oid) = 'DEFAULT', false)
            from pg_inherits i join pg_class d on d.oid = i.inhrelid
            where i.inhparent = to_regclass(@parent) and d.relname ~ @pattern
            """, connection);
        command.Parameters.AddWithValue("parent", $"{table.Schema}.{table.Name}");
        command.Parameters.AddWithValue("pattern", table.WindowPattern);

        var children = new List<Child>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (table.DayOf(reader.GetString(0)) is { } day)
            {
                children.Add(new Child(reader.GetString(0), day, reader.GetBoolean(1), reader.GetBoolean(2)));
            }
        }

        return children;
    }

    private async Task<Outcome> DropAsync(
        NpgsqlConnection connection, Child child, State state, PartitionDropRequest request, CancellationToken ct)
    {
        try
        {
            return state.HasDefault && !child.Pending
                ? await DropInTransactionAsync(connection, child, state, request, ct)
                : await DropConcurrentlyAsync(connection, child, state, request, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return Outcome.LockTimedOut;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Another node detached and dropped it between the listing and now.
            return Outcome.Gone;
        }
    }

    /// <summary>The partition is detached, checked and dropped in one transaction, so a failure leaves it attached.</summary>
    private async Task<Outcome> DropInTransactionAsync(
        NpgsqlConnection connection, Child child, State state, PartitionDropRequest request, CancellationToken ct)
    {
        var name = table.QualifiedWindow(child.Day);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ExecuteAsync(connection, transaction, $"set local lock_timeout = '{LockTimeoutSql}'", ct);
        await ExecuteAsync(connection, transaction, $"alter table {table.Qualified} detach partition {name}", ct);

        if (!state.RowSecurityForced && !await TenantsPastWindowAsync(connection, transaction, name, child.Day, request, ct))
        {
            await transaction.RollbackAsync(ct);
            return Outcome.Retained;
        }

        await ExecuteAsync(connection, transaction, $"drop table {name}", ct);
        await transaction.CommitAsync(ct);
        return Outcome.Dropped;
    }

    /// <summary>
    /// DETACH CONCURRENTLY (or FINALIZE for one a cancelled pass left pending), then the drop.
    /// Cannot run in a transaction, so the tenant check is made before the detach.
    /// </summary>
    private async Task<Outcome> DropConcurrentlyAsync(
        NpgsqlConnection connection, Child child, State state, PartitionDropRequest request, CancellationToken ct)
    {
        var name = table.QualifiedWindow(child.Day);
        try
        {
            await ExecuteAsync(connection, null, $"set lock_timeout = '{LockTimeoutSql}'", ct);
            await ExecuteAsync(connection, null, $"set statement_timeout = {DetachMilliseconds}", ct);

            if (!child.Pending && !state.RowSecurityForced
                && !await TenantsPastWindowAsync(connection, null, name, child.Day, request, ct))
            {
                return Outcome.Retained;
            }

            var how = child.Pending ? "finalize" : "concurrently";
            try
            {
                await ExecuteAsync(
                    connection, null, $"alter table {table.Qualified} detach partition {name} {how}", ct,
                    (int)_detachTimeout.TotalSeconds + 15);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled)
            {
                return Outcome.Interrupted;
            }

            await ExecuteAsync(connection, null, $"drop table {name}", ct);
            return Outcome.Dropped;
        }
        finally
        {
            await ResetTimeoutsAsync(connection);
        }
    }

    private static async Task ResetTimeoutsAsync(NpgsqlConnection connection)
    {
        try
        {
            await ExecuteAsync(connection, null, "reset statement_timeout", CancellationToken.None);
            await ExecuteAsync(connection, null, "reset lock_timeout", CancellationToken.None);
        }
        catch (NpgsqlException)
        {
            // The connection is gone, and a new one starts with neither set.
        }
    }

    /// <summary>
    /// Whether every tenant with a row in the partition is past its window at the partition's end.
    /// An empty partition is. Reads the tenants by a skip scan over the key's tenant prefix.
    /// </summary>
    private static async Task<bool> TenantsPastWindowAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string partition, DateOnly day,
        PartitionDropRequest request, CancellationToken ct)
    {
        var tenants = new List<string>();
        await using (var command = new NpgsqlCommand(
            $"""
            with recursive t(tenant) as (
                select min(tenant_id) from {partition}
                union all
                select (select min(tenant_id) from {partition} where tenant_id > t.tenant)
                from t where t.tenant is not null)
            select tenant from t where tenant is not null
            """, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                tenants.Add(reader.GetString(0));
            }
        }

        var end = EndOf(day);
        return tenants.All(tenant => request.CutoffFor(tenant) is { } cutoff && end <= cutoff);
    }

    private static string LockTimeoutSql =>
        ((int)LockTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s";

    private string DetachMilliseconds =>
        ((int)_detachTimeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);

    private static async Task ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken ct, int timeoutSeconds = 30)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = timeoutSeconds };
        await command.ExecuteNonQueryAsync(ct);
    }
}
