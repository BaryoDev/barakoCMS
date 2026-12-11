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
/// Which partitions. A child of the table is a day partition only when it is in the table's schema,
/// its name is the table's name, <c>_p</c> and a date, and its bounds are exactly that UTC day, read
/// from the catalog as instants. Any other child is never dropped, and is counted as unknown so the
/// pass is partial and the row delete reaches its rows. A day partition is dropped when its day is
/// older than the newest windows the creator keeps current and the day after it ends is not later
/// than the cutoff of every tenant that has a row in it. The last rule is why a row is kept up to
/// one window longer than its tenant's setting, never shorter.
///
/// How. A DEFAULT partition on the table, which Marten creates with it, makes PostgreSQL refuse
/// DETACH CONCURRENTLY (55000). The detach and the drop then run in one transaction under
/// <see cref="LockTimeout"/> and <see cref="DropStatementTimeout"/>, so they happen together or not at
/// all, and a timeout leaves the partition attached for the next pass. The tenant scan is made
/// before the transaction, so a partition that is kept never takes the lock. Without a DEFAULT
/// partition the detach is CONCURRENTLY: it takes no lock that blocks readers or writers while it
/// waits for older transactions, so it runs without a lock timeout and is bounded by a statement
/// timeout instead. A cancelled one leaves the partition marked pending detach. PostgreSQL then
/// refuses every other detach on the table, so the next pass finishes a pending one first, whether
/// or not it is still due.
///
/// Tenants. The tenants with rows in a partition are read before the detach, by a skip scan over the
/// key's tenant prefix, so a day of rows is not scanned. A tenant that is not past its window keeps
/// the partition. A row stamped for an old day by such a tenant between that read and the detach
/// would go with the partition. Every row in a partition is older than its day's end, and the
/// window is one number for every tenant, so that row is past its window as well. With the tenant
/// filter enforced by the database a partition cannot be read without naming a tenant, so the check
/// is left out and the registry list the pass was given decides.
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
    /// How long the transaction that detaches and drops waits for the table's lock. The wait queues
    /// every reader and writer of the table behind it, so it is short, and the same two seconds the
    /// creator of the partitions waits. Also the wait for the drop after a concurrent detach.
    /// </summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The longest any one statement of that transaction runs. The lock is held from the detach to the
    /// commit, so this bounds the hold: normally milliseconds, never more than two statements of this.
    /// </summary>
    public static readonly TimeSpan DropStatementTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a concurrent detach runs before it is cancelled and left for the next pass.</summary>
    public static readonly TimeSpan DefaultDetachTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Days before today a partition is never dropped, the days the creator keeps current.</summary>
    public const int NewestKeptDays = WebhookDeliveryPartitioning.WindowsBehind;

    private readonly TimeSpan _detachTimeout = detachTimeout ?? DefaultDetachTimeout;

    /// <summary>Tests only: runs after the children are listed and before any is dropped.</summary>
    internal Func<CancellationToken, Task>? AfterListing { get; set; }

    private enum Outcome { Dropped, Retained, Gone, TimedOut, Interrupted, Orphaned }

    private sealed record Child(
        string Schema, string Name, bool Pending, bool IsDefault, DateTimeOffset? From, DateTimeOffset? To);

    private sealed record Window(string Name, DateOnly Day, bool Pending);

    private sealed record State(bool Partitioned, bool RowSecurityForced, bool HasDefault);

    private sealed class Tally
    {
        public List<string> Dropped { get; } = [];
        public List<string> Orphaned { get; } = [];
        public int Retained { get; set; }
        public int Interrupted { get; set; }
        public bool TimedOut { get; set; }
        public bool LeaseLost { get; set; }
        public Exception? Failure { get; set; }
    }

    /// <summary>Whether a day partition may be dropped at all, given the cutoff and today.</summary>
    internal static bool IsDroppable(DateOnly day, PartitionDropRequest request)
    {
        if (day >= request.Today.AddDays(-NewestKeptDays))
        {
            return false;
        }

        return EndOf(day) <= request.Cutoff;
    }

    internal static DateTimeOffset StartOf(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    internal static DateTimeOffset EndOf(DateOnly day) => StartOf(day.AddDays(1));

    /// <summary>Whether a child's bounds are exactly the UTC day its name says.</summary>
    internal static bool IsExactlyOneDay(DateOnly day, DateTimeOffset? from, DateTimeOffset? to) =>
        day < DateOnly.MaxValue && from == StartOf(day) && to == EndOf(day);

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

        var (windows, unknown) = Classify(await ChildrenAsync(connection, ct));
        if (AfterListing is { } hook)
        {
            await hook(ct);
        }

        var pastCutoff = windows.Where(w => !w.Pending && EndOf(w.Day) <= request.Cutoff).ToList();
        var droppable = pastCutoff.Where(w => IsDroppable(w.Day, request)).OrderBy(w => w.Day);
        var due = windows.Where(w => w.Pending).OrderBy(w => w.Day).Concat(droppable).ToList();
        var taken = due.Take(MaxWindowsPerPass).ToList();

        var tally = new Tally { Retained = pastCutoff.Count - due.Count(w => !w.Pending) };
        await DropAllAsync(connection, taken, state, request, isHeld, tally, ct);

        return new PartitionDropResult(
            true, tally.Dropped, tally.Retained, due.Count - taken.Count, tally.TimedOut, tally.Interrupted,
            tally.LeaseLost, unknown, tally.Failure, tally.Orphaned);
    }

    /// <summary>
    /// Splits the children into the day partitions this code made and a count of every other child
    /// except Marten's own DEFAULT partition.
    /// </summary>
    private (List<Window> Windows, int Unknown) Classify(List<Child> children)
    {
        var windows = new List<Window>();
        var unknown = 0;
        foreach (var child in children)
        {
            var inSchema = child.Schema == table.Schema;
            if (inSchema && child.IsDefault && child.Name == table.DefaultName)
            {
                continue;
            }

            if (inSchema && !child.IsDefault && table.DayOf(child.Name) is { } day && IsExactlyOneDay(day, child.From, child.To))
            {
                windows.Add(new Window(child.Name, day, child.Pending));
            }
            else
            {
                unknown++;
            }
        }

        return (windows, unknown);
    }

    private async Task DropAllAsync(
        NpgsqlConnection connection, List<Window> taken, State state, PartitionDropRequest request,
        Func<CancellationToken, Task<bool>>? isHeld, Tally tally, CancellationToken ct)
    {
        foreach (var window in taken)
        {
            if (isHeld is not null && !await isHeld(ct))
            {
                tally.LeaseLost = true;
                return;
            }

            try
            {
                var outcome = await DropAsync(connection, window, state, request, ct);
                if (!Record(outcome, window, tally))
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                tally.Failure = ex;
                return;
            }
        }
    }

    /// <summary>Counts an outcome. False when the pass has to stop.</summary>
    private static bool Record(Outcome outcome, Window window, Tally tally)
    {
        switch (outcome)
        {
            case Outcome.Dropped:
                tally.Dropped.Add(window.Name);
                return true;
            case Outcome.Retained:
                tally.Retained++;
                return true;
            case Outcome.Orphaned:
                tally.Orphaned.Add(window.Name);
                return false;
            case Outcome.Interrupted:
                // PostgreSQL refuses another detach while one is pending, so the pass ends here.
                tally.Interrupted++;
                return false;
            case Outcome.TimedOut:
                tally.TimedOut = true;
                return false;
            default:
                return true;
        }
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

    /// <summary>
    /// Every child of the table, in any schema, with its bounds cast to instants by the server, so
    /// the session's time zone and date style cannot change what they mean.
    /// </summary>
    private async Task<List<Child>> ChildrenAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select n.nspname, d.relname, i.inhdetachpending,
                   coalesce(pg_get_expr(d.relpartbound, d.oid) = 'DEFAULT', false),
                   (b.m)[1]::timestamptz, (b.m)[2]::timestamptz
            from pg_inherits i
            join pg_class d on d.oid = i.inhrelid
            join pg_namespace n on n.oid = d.relnamespace
            left join lateral (
                select regexp_match(pg_get_expr(d.relpartbound, d.oid),
                                    '^FOR VALUES FROM \(''([^'']+)''\) TO \(''([^'']+)''\)$') as m) b on true
            where i.inhparent = to_regclass(@parent)
            """, connection);
        command.Parameters.AddWithValue("parent", $"{table.Schema}.{table.Name}");

        var children = new List<Child>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            children.Add(new Child(
                reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return children;
    }

    private async Task<Outcome> DropAsync(
        NpgsqlConnection connection, Window window, State state, PartitionDropRequest request, CancellationToken ct)
    {
        try
        {
            return state.HasDefault && !window.Pending
                ? await DropInTransactionAsync(connection, window, state, request, ct)
                : await DropConcurrentlyAsync(connection, window, state, request, ct);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled)
        {
            return Outcome.TimedOut;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ObjectNotInPrerequisiteState)
        {
            // Another detach is pending on the table.
            return Outcome.Interrupted;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Another node detached and dropped it between the listing and now.
            return Outcome.Gone;
        }
    }

    /// <summary>
    /// The partition is detached and dropped in one transaction, so a failure leaves it attached. The
    /// tenants are read first, outside the transaction, so a kept partition never takes the lock.
    /// </summary>
    private async Task<Outcome> DropInTransactionAsync(
        NpgsqlConnection connection, Window window, State state, PartitionDropRequest request, CancellationToken ct)
    {
        var name = table.QualifiedWindow(window.Day);
        if (!state.RowSecurityForced && !await TenantsPastWindowAsync(connection, name, window.Day, request, ct))
        {
            return Outcome.Retained;
        }

        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ExecuteAsync(connection, transaction, $"set local lock_timeout = '{Seconds(LockTimeout)}s'", ct);
        await ExecuteAsync(connection, transaction, $"set local statement_timeout = '{Seconds(DropStatementTimeout)}s'", ct);
        await ExecuteAsync(connection, transaction, $"alter table {table.Qualified} detach partition {name}", ct);
        await ExecuteAsync(connection, transaction, $"drop table {name}", ct);
        await transaction.CommitAsync(ct);
        return Outcome.Dropped;
    }

    /// <summary>
    /// DETACH CONCURRENTLY (or FINALIZE for one a cancelled pass left pending), then the drop. It
    /// cannot run in a transaction, so the tenants are read before it. The detach waits for older
    /// transactions without blocking readers or writers (SHARE UPDATE EXCLUSIVE on the table, which
    /// no read or write conflicts with), so it has no lock timeout and the statement timeout ends it.
    /// </summary>
    private async Task<Outcome> DropConcurrentlyAsync(
        NpgsqlConnection connection, Window window, State state, PartitionDropRequest request, CancellationToken ct)
    {
        var name = table.QualifiedWindow(window.Day);
        try
        {
            if (!window.Pending && !state.RowSecurityForced
                && !await TenantsPastWindowAsync(connection, name, window.Day, request, ct))
            {
                return Outcome.Retained;
            }

            await ExecuteAsync(connection, null, "set lock_timeout = 0", ct);
            await ExecuteAsync(connection, null, $"set statement_timeout = {DetachMilliseconds}", ct);
            var how = window.Pending ? "finalize" : "concurrently";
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

            return await DropDetachedAsync(connection, name, ct);
        }
        finally
        {
            await ResetTimeoutsAsync(connection);
        }
    }

    /// <summary>The drop after a finished detach. A failure leaves an ordinary table nothing reads, named in the log.</summary>
    private static async Task<Outcome> DropDetachedAsync(NpgsqlConnection connection, string name, CancellationToken ct)
    {
        try
        {
            await ExecuteAsync(connection, null, $"set lock_timeout = '{Seconds(LockTimeout)}s'", ct);
            await ExecuteAsync(connection, null, "set statement_timeout = 0", ct);
            await ExecuteAsync(connection, null, $"drop table {name}", ct);
            return Outcome.Dropped;
        }
        catch (PostgresException)
        {
            return Outcome.Orphaned;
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
    /// An empty partition is. Reads the tenants by a skip scan over the key's tenant prefix, with an
    /// ordinary read lock on the partition, so it does not hold up a writer.
    /// </summary>
    private static async Task<bool> TenantsPastWindowAsync(
        NpgsqlConnection connection, string partition, DateOnly day, PartitionDropRequest request, CancellationToken ct)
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
            """, connection))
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

    private static string Seconds(TimeSpan span) => ((int)span.TotalSeconds).ToString(CultureInfo.InvariantCulture);

    private string DetachMilliseconds =>
        ((int)_detachTimeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);

    private static async Task ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken ct, int timeoutSeconds = 30)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = timeoutSeconds };
        await command.ExecuteNonQueryAsync(ct);
    }
}
