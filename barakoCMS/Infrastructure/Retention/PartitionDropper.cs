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

/// <summary>A child of the partitioned table as the catalog lists it, with its bounds read as instants.</summary>
internal sealed record PartitionChild(
    string Schema, string Name, bool Pending, bool IsDefault, DateTimeOffset? From, DateTimeOffset? To);

/// <summary>
/// Detaches and drops the day partitions of one table that are wholly past retention. Every
/// identifier in a statement comes from <see cref="PartitionedTable"/>, which builds it from a
/// constant name and a <see cref="DateOnly"/> and quotes it. No tenant, row or setting text is in a
/// statement.
/// </summary>
/// <remarks>
/// Which partitions. A child of the table is a day partition only when it is in the table's schema,
/// its name is the table's name, <c>_p</c> and a date, and its bounds are exactly that UTC day, read
/// from the catalog as instants. Any other child, and a child a detach left pending, is never dropped
/// and is counted as unknown so the pass is not complete and the row delete reaches its rows. A day
/// partition is dropped when its day is older than the newest windows the creator keeps current and
/// the day after it ends is not later than the cutoff of every tenant that has a row in it. The last
/// rule is why a row is kept up to one window longer than its tenant's setting, never shorter.
///
/// How. One path: the detach and the drop run in one transaction, so they happen together or not at
/// all. DETACH CONCURRENTLY is not used, because PostgreSQL refuses it on a table with a DEFAULT
/// partition (55000), which Marten creates with the table. The transaction takes ACCESS EXCLUSIVE on
/// the table: it waits at most <see cref="LockTimeout"/> for it and no statement in it runs longer
/// than <see cref="DropStatementTimeout"/>. Any failure rolls back and leaves the partition
/// attached. The tenants are read before the transaction, so a partition that is kept takes no lock.
///
/// Tenants. The tenants with rows in a partition are read by a skip scan over the key's tenant
/// prefix, so a day of rows is not scanned. A tenant that is not past its window keeps the
/// partition. A row stamped for an old day by such a tenant between that read and the detach would
/// go with the partition. Every row in a partition is older than its day's end, and the window is
/// one number for every tenant, so that row is past its window as well. With the tenant filter
/// enforced by the database a partition cannot be read without naming a tenant, so the check is left
/// out and the registry list the pass was given decides.
/// </remarks>
internal sealed class PartitionDropper(PartitionedTable table)
{
    /// <summary>
    /// The most partitions one pass drops, oldest first. A pass that stops at it is not complete: the
    /// rest wait for the next hourly pass, and the row delete removes their expired rows in the
    /// meantime, as it does with partitioning off. No pass takes the table's lock more than this many times.
    /// </summary>
    public const int MaxWindowsPerPass = 10;

    /// <summary>
    /// How long the transaction that detaches and drops waits for the table's lock. The wait queues
    /// every reader and writer of the table behind it, so it is short, and the same two seconds the
    /// creator of the partitions waits.
    /// </summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The longest any one statement of that transaction runs. The lock is held from the detach to the
    /// commit, so this bounds the hold: normally milliseconds, never more than two statements of this.
    /// </summary>
    public static readonly TimeSpan DropStatementTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Days before today a partition is never dropped, the days the creator keeps current.</summary>
    public const int NewestKeptDays = WebhookDeliveryPartitioning.WindowsBehind;

    internal enum Outcome { Dropped, Retained, Gone, TimedOut, Refused }

    internal sealed record Window(string Name, DateOnly Day);

    private sealed record State(bool Partitioned, bool RowSecurityForced);

    private sealed class Tally
    {
        public List<string> Dropped { get; } = [];
        public bool TimedOut { get; set; }
        public bool Refused { get; set; }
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

    /// <summary>What a PostgreSQL error code means for the drop, or null when it is not one the drop expects.</summary>
    internal static Outcome? OutcomeFor(string sqlState) => sqlState switch
    {
        PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled => Outcome.TimedOut,
        PostgresErrorCodes.ObjectNotInPrerequisiteState => Outcome.Refused,
        PostgresErrorCodes.UndefinedTable => Outcome.Gone,
        _ => null,
    };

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

        var (windows, unknown) = Classify(table, await ChildrenAsync(connection, ct));
        var pastCutoff = windows.Where(w => EndOf(w.Day) <= request.Cutoff).ToList();
        var droppable = pastCutoff.Where(w => IsDroppable(w.Day, request)).OrderBy(w => w.Day).ToList();
        var taken = droppable.Take(MaxWindowsPerPass).ToList();

        var tally = new Tally();
        await DropAllAsync(connection, taken, state, request, isHeld, tally, ct);

        return new PartitionDropResult(
            true, tally.Dropped, pastCutoff.Count, droppable.Count - taken.Count, tally.TimedOut, tally.Refused,
            tally.LeaseLost, unknown, tally.Failure);
    }

    /// <summary>
    /// Splits the children into the day partitions this code made and the names of every other child
    /// except Marten's own DEFAULT partition. A child a detach left pending is one of the others: it
    /// is not ours to finish.
    /// </summary>
    internal static (List<Window> Windows, List<string> Unknown) Classify(PartitionedTable table, IEnumerable<PartitionChild> children)
    {
        var windows = new List<Window>();
        var unknown = new List<string>();
        foreach (var child in children)
        {
            var inSchema = child.Schema == table.Schema;
            if (inSchema && child.IsDefault && child.Name == table.DefaultName && !child.Pending)
            {
                continue;
            }

            if (inSchema && !child.Pending && !child.IsDefault
                && table.DayOf(child.Name) is { } day && IsExactlyOneDay(day, child.From, child.To))
            {
                windows.Add(new Window(child.Name, day));
            }
            else
            {
                unknown.Add($"{child.Schema}.{child.Name}");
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
            try
            {
                if (isHeld is not null && !await isHeld(ct))
                {
                    tally.LeaseLost = true;
                    return;
                }

                if (!Record(await DropAsync(connection, window, state, request, ct), window, tally))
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
            case Outcome.TimedOut:
                tally.TimedOut = true;
                return false;
            case Outcome.Refused:
                tally.Refused = true;
                return false;
            default:
                return true;
        }
    }

    private async Task<State> ReadStateAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select c.relkind::text = 'p', c.relforcerowsecurity from pg_class c where c.oid = to_regclass(@parent)", connection);
        command.Parameters.AddWithValue("parent", $"{table.Schema}.{table.Name}");
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new State(reader.GetBoolean(0), reader.GetBoolean(1))
            : new State(false, false);
    }

    /// <summary>
    /// Every child of the table, in any schema, with its bounds cast to instants by the server, so
    /// the session's time zone and date style cannot change what they mean.
    /// </summary>
    private async Task<List<PartitionChild>> ChildrenAsync(NpgsqlConnection connection, CancellationToken ct)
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

        var children = new List<PartitionChild>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            children.Add(new PartitionChild(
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
            return await DropInTransactionAsync(connection, window, state, request, ct);
        }
        catch (PostgresException ex) when (OutcomeFor(ex.SqlState) is { } outcome)
        {
            // A timeout, a refusal because a detach is pending, or a partition another node already dropped.
            return outcome;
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

    private static async Task ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(ct);
    }
}
