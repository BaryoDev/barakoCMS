using System.Globalization;
using System.Text.RegularExpressions;
using barakoCMS.Infrastructure.Migrations;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Npgsql;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using static barakoCMS.Infrastructure.Partitioning.WebhookDeliveryMoveSql;

namespace barakoCMS.Infrastructure.Partitioning;

internal enum MoveMode
{
    /// <summary>Prepare if needed, then swap. The API is stopped.</summary>
    Move,

    /// <summary>Copy while the API serves, and stop before the swap.</summary>
    Prepare,

    /// <summary>Say where the move stands and change nothing.</summary>
    Status,

    /// <summary>Remove what a prepare made, before the swap.</summary>
    Abort,
}

internal sealed record MoveOptions
{
    /// <summary>Rows per batch and per tenant.</summary>
    public int BatchSize { get; init; } = 5000;

    /// <summary>Between batches, so replicas and autovacuum keep up.</summary>
    public TimeSpan PauseBetweenBatches { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>How long the swap waits for the lock on the old table before it lets go and tries again.</summary>
    public TimeSpan SwapLockTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public int LockAttempts { get; init; } = 6;

    public TimeSpan RetryPause { get; init; } = TimeSpan.FromSeconds(2);

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>Tests only: runs after each batch is written, with the batch count so far.</summary>
    public Func<int, CancellationToken, Task>? AfterBatch { get; init; }

    /// <summary>Tests only: stands in for the server's version number, which a test server cannot change.</summary>
    public int? ServerVersionNumber { get; init; }
}

/// <summary>The move stopped because the database is in a state it will not act on. Nothing was changed by the step that threw.</summary>
internal sealed class MoveRefusedException(string message) : Exception(message);

internal sealed record MoveState(
    int ServerVersion, string? OldKind, string? StageKind, bool KeptExists, bool ProgressExists, bool TriggerExists);

/// <summary>The table and the policy statements Marten writes for the partitioned declaration.</summary>
internal sealed record StageDdl(string Table, IReadOnlyList<string> Policy);

/// <summary>
/// Moves the webhook delivery table of an existing database to the partitioned declaration, copying
/// while the API serves and swapping in one short transaction (#622).
/// </summary>
/// <remarks>
/// The partitioned parent is not written by hand. Marten writes the DDL for the build's own
/// declaration and this class creates it under a second name, so what the swap leaves is what
/// <c>db-assert</c> expects. The order is:
/// <list type="number">
/// <item>Prepare, with the API serving. Create the copy and its day partitions. Put a trigger on the
/// old table, so every insert, update and delete after that point reaches the copy. Then copy what
/// was there, a batch of one tenant at a time, resuming from a recorded position after a stop.</item>
/// <item>Swap, with the API stopped. In one transaction, take the old table's lock, apply the deletes
/// the trigger noted, check both tables hold the same number of rows, rename the old table to
/// <see cref="WebhookDeliveryPartitioning.KeptTableName"/>, give the copy the names Marten declares
/// and the tenant policy, and drop the trigger. A failure rolls all of it back.</item>
/// </list>
/// Every step can be run again. A second move on a database that has been moved finds a partitioned
/// table and says so. The old table is kept, and is the way back.
/// </remarks>
internal sealed partial class WebhookDeliveryMove(
    IDocumentStore store,
    Func<CancellationToken, Task<IReadOnlyList<string>>> listTenants,
    bool tenantFilterEnforced,
    TextWriter output,
    MoveOptions? options = null)
{
    /// <summary>Held for the whole run, so two commands never move the same table.</summary>
    public const long LockKey = 8_242_026_622L;

    private readonly MoveOptions _options = options ?? new MoveOptions();

    public async Task<int> RunAsync(MoveMode mode, CancellationToken ct)
    {
        try
        {
            await using var lease = await AdvisoryLease.AcquireAsync(store, LockKey, ct);
            if (lease is null)
            {
                output.WriteLine("Another db-partition run holds the lock on this database. Nothing was changed.");
                return 1;
            }

            await using var connection = store.Storage.Database.CreateConnection();
            await connection.OpenAsync(ct);
            return await RunLockedAsync(mode, connection, ct);
        }
        catch (MoveRefusedException ex)
        {
            output.WriteLine($"refused    {ex.Message}");
            return 1;
        }
        catch (OperationCanceledException)
        {
            output.WriteLine(
                "cancelled  The copy stays as far as it got. Run the command again and it carries on from there, "
                + "or run it with --abort to remove it.");
            return 1;
        }
        catch (NpgsqlException ex)
        {
            output.WriteLine($"failed     {MigrationLedger.Describe(ex)}");
            output.WriteLine("Nothing is half applied: the swap is one transaction, and a copy that stopped carries on when the command is run again.");
            return 1;
        }
    }

    private async Task<int> RunLockedAsync(MoveMode mode, NpgsqlConnection connection, CancellationToken ct)
    {
        if (store.Options.DatabaseSchemaName != WebhookDeliveryPartitioning.Schema)
        {
            throw new MoveRefusedException(
                $"This store keeps its tables in schema {store.Options.DatabaseSchemaName}. The move names {WebhookDeliveryPartitioning.Schema} only.");
        }

        var state = await ProbeAsync(connection, ct);
        if (mode == MoveMode.Status)
        {
            return await StatusAsync(connection, state, ct);
        }

        if (state.ServerVersion < WebhookDeliveryPartitioning.MinimumServerVersionNumber)
        {
            throw new MoveRefusedException(
                $"This PostgreSQL server reports version number {state.ServerVersion}. Partitioning the webhook deliveries needs "
                + "PostgreSQL 14 or later. Nothing was changed.");
        }

        return mode == MoveMode.Abort
            ? await AbortAsync(connection, state, ct)
            : await MoveAsync(mode, connection, state, ct);
    }

    private async Task<MoveState> ProbeAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(Probe, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new MoveState(
            _options.ServerVersionNumber ?? reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetBoolean(3),
            reader.GetBoolean(4),
            reader.GetBoolean(5));
    }

    private async Task<int> MoveAsync(MoveMode mode, NpgsqlConnection connection, MoveState state, CancellationToken ct)
    {
        if (state.OldKind is null)
        {
            output.WriteLine($"nothing    {Old} does not exist, so there is nothing to move. A start creates it partitioned when the setting is on.");
            return 0;
        }

        if (state.OldKind == "p")
        {
            var kept = state.KeptExists ? $" The unpartitioned table is kept as {Kept}." : string.Empty;
            output.WriteLine($"already    {Old} is a partitioned table. Nothing to do.{kept}");
            return 0;
        }

        RequireMovable(state);
        var ddl = BuildStageDdl();
        await RequireColumnsAsync(connection, null, WebhookDeliveryPartitioning.TableName, OldColumns, ct);

        await PrepareAsync(connection, state, ddl, ct);
        if (mode == MoveMode.Prepare)
        {
            output.WriteLine("prepared   The copy is up to date and the trigger keeps it so. Stop the API and run db-partition webhook-deliveries to swap.");
            return 0;
        }

        await SwapWithRetryAsync(connection, ddl, ct);
        await FinishAsync(connection, ct);
        return 0;
    }

    private static void RequireMovable(MoveState state)
    {
        if (state.OldKind != "r")
        {
            throw new MoveRefusedException($"{Old} is not an ordinary table (relkind '{state.OldKind}').");
        }

        if (state.KeptExists)
        {
            throw new MoveRefusedException(
                $"{Kept} exists next to an unpartitioned {Old}. A move left it, or someone made it. Rename or drop it, then run this again.");
        }

        if (state.StageKind is not null && !state.ProgressExists)
        {
            throw new MoveRefusedException(
                $"{Stage} exists and this command did not make it (its bookkeeping table is missing). Drop it or run db-partition webhook-deliveries --abort.");
        }

        if (state.StageKind is null && (state.ProgressExists || state.TriggerExists))
        {
            throw new MoveRefusedException(
                "A trigger or bookkeeping table of an earlier prepare is there without its copy. Run db-partition webhook-deliveries --abort, then again.");
        }

        if (state.StageKind is not null and not "p")
        {
            throw new MoveRefusedException($"{Stage} exists and is not a partitioned table.");
        }
    }

    /// <summary>
    /// What Marten writes to create the delivery table the build declares, with the table's name
    /// changed to <see cref="StageName"/> so it can sit beside the old one.
    /// </summary>
    private StageDdl BuildStageDdl()
    {
        var feature = (store as DocumentStore)?.Options.Storage.FindFeature(typeof(WebhookDelivery))
            ?? throw new MoveRefusedException("This command needs the document store the host builds, and was given another kind.");
        var migrator = new PostgresqlMigrator();

        string Write(ISchemaObject schemaObject)
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            schemaObject.WriteCreateStatement(migrator, writer);
            return writer.ToString();
        }

        var table = Write(feature.Objects.OfType<Table>().Single());
        if (!PartitionByRange().IsMatch(table))
        {
            throw new MoveRefusedException(
                $"This build does not declare {WebhookDeliveryPartitioning.TableName} as partitioned. Run the command with "
                + $"{WebhookDeliveryPartitioning.EnabledKey}=true.");
        }

        if (table.Contains("_p622", StringComparison.Ordinal) || Dropping().IsMatch(table))
        {
            throw new MoveRefusedException("Marten's statements for the table were not what this command expects, so it did not run them.");
        }

        var policy = feature.Objects.Where(o => o is not Table).Select(Write).ToList();
        return new StageDdl(
            table.Replace(WebhookDeliveryPartitioning.TableName, StageName, StringComparison.Ordinal), policy);
    }

    [GeneratedRegex(@"partition\s+by\s+range", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartitionByRange();

    [GeneratedRegex(@"\bdrop\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Dropping();

    private async Task PrepareAsync(NpgsqlConnection connection, MoveState state, StageDdl ddl, CancellationToken ct)
    {
        await CreateStageAsync(connection, state, ddl, ct);
        await Execute(connection, CopyFunctionBody, ct);
        if (!state.TriggerExists)
        {
            await WithLockRetryAsync("create the trigger on the old table", () => CreateTriggerAsync(connection, ct), ct);
            output.WriteLine($"trigger    Writes to {Old} now reach {Stage} as well.");
        }

        var tenants = await listTenants(ct);
        await EnsureStageWindowsAsync(connection, tenants, ct);
        if (!await HasMarkerAsync(connection, null, ct))
        {
            await BackfillAsync(connection, tenants, ct);
            await ExecuteWith(connection, WriteMarker, ct, "name", BackfillComplete);
        }

        await Execute(connection, $"analyze {Stage}", ct);
    }

    private async Task CreateStageAsync(NpgsqlConnection connection, MoveState state, StageDdl ddl, CancellationToken ct)
    {
        if (state.StageKind is not null)
        {
            output.WriteLine($"resuming   {Stage} exists from an earlier prepare.");
            return;
        }

        await using var tx = await connection.BeginTransactionAsync(ct);
        await Execute(connection, CreateHelperTables, ct, tx);
        await Execute(connection, ddl.Table, ct, tx);
        await RequireColumnsAsync(connection, tx, StageName, StageColumns, ct);
        await tx.CommitAsync(ct);
        output.WriteLine($"created    {Stage}, partitioned the way this build declares {WebhookDeliveryPartitioning.TableName}.");
    }

    private async Task CreateTriggerAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        await Execute(connection, LockTimeoutSql(_options.SwapLockTimeout), ct, tx);
        await Execute(connection, CreateTrigger, ct, tx);
        await tx.CommitAsync(ct);
    }

    private static string LockTimeoutSql(TimeSpan timeout) =>
        $"set local lock_timeout = '{(int)timeout.TotalMilliseconds}ms'";

    private async Task RequireColumnsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, string table, string[] expected, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand(ColumnsOf, connection, tx))
        {
            command.Parameters.AddWithValue("name", table);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                found.Add(reader.GetString(0));
            }
        }

        if (!found.SetEquals(expected))
        {
            throw new MoveRefusedException(
                $"{table} has the columns [{string.Join(", ", found.Order(StringComparer.Ordinal))}] and this command expects "
                + $"[{string.Join(", ", expected)}]. It copies by name, so a column it does not know would be lost.");
        }
    }

    private async Task EnsureStageWindowsAsync(NpgsqlConnection connection, IReadOnlyList<string> tenants, CancellationToken ct)
    {
        var (oldest, newest) = await CreatedAtRangeAsync(connection, tenants, ct);
        var (first, last) = WindowRange(oldest, newest, _options.Clock());
        var report = await WebhookDeliveryPartitioning.EnsureWindowsAsync(connection, StageName, first, last, ct);
        if (report.BlockedDays.Count > 0)
        {
            throw new MoveRefusedException(
                $"{Stage} could not get a partition for {string.Join(", ", report.BlockedDays)}: its DEFAULT partition holds rows for them.");
        }

        output.WriteLine($"windows    A partition for each day from {first:yyyy-MM-dd} to {last:yyyy-MM-dd}. Older rows go to the DEFAULT partition.");
    }

    /// <summary>
    /// The days to give a partition: one before the oldest row to one after the newest, never more
    /// than <see cref="WebhookDeliveryPartitioning.MaxWindowsBack"/> behind it, and always today
    /// through <see cref="WebhookDeliveryPartitioning.WindowsAhead"/> days on.
    /// </summary>
    internal static (DateOnly First, DateOnly Last) WindowRange(DateTimeOffset? oldest, DateTimeOffset? newest, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var newestDay = newest is { } n && DateOnly.FromDateTime(n.UtcDateTime) > today ? DateOnly.FromDateTime(n.UtcDateTime) : today;
        var first = oldest is { } o
            ? DateOnly.FromDateTime(o.UtcDateTime).AddDays(-1)
            : today.AddDays(-WebhookDeliveryPartitioning.WindowsBehind);
        var floor = newestDay.AddDays(-WebhookDeliveryPartitioning.MaxWindowsBack);
        var ahead = today.AddDays(WebhookDeliveryPartitioning.WindowsAhead);
        var last = newestDay.AddDays(1) > ahead ? newestDay.AddDays(1) : ahead;
        return (first < floor ? floor : first, last);
    }

    private async Task<(DateTimeOffset? Oldest, DateTimeOffset? Newest)> CreatedAtRangeAsync(
        NpgsqlConnection connection, IReadOnlyList<string> tenants, CancellationToken ct)
    {
        DateTimeOffset? oldest = null;
        DateTimeOffset? newest = null;

        async Task ReadAsync(string sql, string? tenant)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            if (tenant is not null)
            {
                command.Parameters.AddWithValue("tenant", tenant);
            }

            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            if (!reader.IsDBNull(0) && reader.GetFieldValue<DateTimeOffset>(0) is var low && (oldest is null || low < oldest))
            {
                oldest = low;
            }

            if (!reader.IsDBNull(1) && reader.GetFieldValue<DateTimeOffset>(1) is var high && (newest is null || high > newest))
            {
                newest = high;
            }
        }

        // The old table filters by the session's tenant when the database enforces it, so each
        // tenant is read as itself. Otherwise one read over the table covers every tenant.
        if (!tenantFilterEnforced)
        {
            await ReadAsync(CreatedAtRange, null);
            return (oldest, newest);
        }

        foreach (var tenant in tenants)
        {
            await ExecuteWith(connection, SetTenant, ct, "tenant", tenant);
            await ReadAsync(CreatedAtRangeOfTenant, tenant);
        }

        return (oldest, newest);
    }

    private static async Task Execute(NpgsqlConnection connection, string sql, CancellationToken ct, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecuteWith(
        NpgsqlConnection connection, string sql, CancellationToken ct, string name, object value, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(ct);
    }
}
