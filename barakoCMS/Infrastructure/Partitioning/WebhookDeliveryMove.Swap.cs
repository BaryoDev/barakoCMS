using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using static barakoCMS.Infrastructure.Partitioning.WebhookDeliveryMoveSql;

namespace barakoCMS.Infrastructure.Partitioning;

internal sealed partial class WebhookDeliveryMove
{
    private async Task BackfillAsync(NpgsqlConnection connection, IReadOnlyList<string> tenants, CancellationToken ct)
    {
        var batches = 0;
        foreach (var tenant in tenants)
        {
            var (last, done) = await ReadProgressAsync(connection, tenant, ct);
            if (done)
            {
                continue;
            }

            // Names the tenant to the database before every read, so a database that enforces the
            // tenant filter shows this connection that tenant's rows and no one else's.
            await ExecuteWith(connection, SetTenant, ct, "tenant", tenant);
            long copied = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var (taken, lastId) = await CopyBatchAsync(connection, tenant, last, ct);
                copied += taken;
                batches++;
                last = lastId ?? last;
                if (taken > 0)
                {
                    await WriteProgressAsync(connection, tenant, last, false, ct);
                }

                if (_options.AfterBatch is { } afterBatch)
                {
                    await afterBatch(batches, ct);
                }

                if (taken < _options.BatchSize)
                {
                    break;
                }

                if (_options.PauseBetweenBatches > TimeSpan.Zero)
                {
                    await Task.Delay(_options.PauseBetweenBatches, ct);
                }
            }

            await WriteProgressAsync(connection, tenant, last, true, ct);
            output.WriteLine($"copied     {tenant}: {copied.ToString(CultureInfo.InvariantCulture)} row(s) in this run.");
        }
    }

    private async Task<(int Taken, Guid? LastId)> CopyBatchAsync(
        NpgsqlConnection connection, string tenant, Guid? after, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(CopyBatch, connection);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
        command.Parameters.AddWithValue("size", _options.BatchSize);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
    }

    private static async Task<(Guid? Last, bool Done)> ReadProgressAsync(
        NpgsqlConnection connection, string tenant, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(ReadProgress, connection);
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? (reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.GetBoolean(1))
            : (null, false);
    }

    private static async Task WriteProgressAsync(
        NpgsqlConnection connection, string tenant, Guid? last, bool done, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(WriteProgress, connection);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.Add(new NpgsqlParameter("last", NpgsqlDbType.Uuid) { Value = (object?)last ?? DBNull.Value });
        command.Parameters.AddWithValue("done", done);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Runs <paramref name="action"/> again when PostgreSQL gave up waiting for a lock, up to
    /// <see cref="MoveOptions.LockAttempts"/> times. A statement that waits for a lock on the old
    /// table queues every later reader and writer behind it, so none waits long.
    /// </summary>
    private async Task WithLockRetryAsync(string what, Func<Task> action, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                if (attempt >= _options.LockAttempts)
                {
                    throw new MoveRefusedException(
                        $"Could not {what}: another session held a lock on {Old} through {attempt} tries. A long transaction, "
                        + "or the API, is using the table. Stop the API and run this again. Nothing was changed.");
                }

                output.WriteLine($"waiting    Could not {what} (attempt {attempt} of {_options.LockAttempts}): the table is locked by another session.");
                await Task.Delay(_options.RetryPause, ct);
            }
        }
    }

    private Task SwapWithRetryAsync(NpgsqlConnection connection, StageDdl ddl, CancellationToken ct) =>
        WithLockRetryAsync("take the lock to swap the tables", () => SwapAsync(connection, ddl, ct), ct);

    /// <summary>
    /// The swap, in one transaction. It refuses unless the copy was finished, and checks the copy
    /// against the table under the lock, so a write the trigger missed would show as a difference
    /// and roll everything back.
    /// </summary>
    private async Task SwapAsync(NpgsqlConnection connection, StageDdl ddl, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        await Execute(connection, LockTimeoutSql(_options.SwapLockTimeout), ct, tx);
        await Execute(connection, $"lock table {Old} in access exclusive mode", ct, tx);

        if (!await HasMarkerAsync(connection, tx, ct))
        {
            throw new MoveRefusedException("The copy has not finished. Run db-partition webhook-deliveries --prepare, then this again.");
        }

        // The old table is the application's own, locked here, so the transaction may see every
        // tenant's rows on it without naming one. The setting goes back before the commit.
        var forced = await ScalarAsync<bool>(connection, RowLevelSecurityForced, ct, tx);
        if (forced)
        {
            await Execute(connection, $"alter table {Old} no force row level security", ct, tx);
        }

        await Execute(connection, ApplyDeletes, ct, tx);
        await RequireSameRowCountAsync(connection, tx, ct);

        await Execute(connection, $"alter table {Old} rename to {WebhookDeliveryPartitioning.KeptTableName}", ct, tx);
        await Execute(connection, RenameOldIndexes, ct, tx);
        await Execute(connection, RenameStage, ct, tx);
        await Execute(connection, DropHelpers, ct, tx);
        if (forced)
        {
            await Execute(connection, $"alter table {Kept} force row level security", ct, tx);
        }

        foreach (var statement in ddl.Policy)
        {
            await Execute(connection, statement, ct, tx);
        }

        await Execute(connection, WebhookDeliveryPartitioning.CopyTenantPolicyToPartitionsSql(WebhookDeliveryPartitioning.TableName), ct, tx);
        await tx.CommitAsync(ct);
    }

    private async Task RequireSameRowCountAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        var inOld = await ScalarAsync<long>(connection, $"select count(*) from {Old}", ct, tx);
        var inCopy = await ScalarAsync<long>(connection, $"select count(*) from {Stage}", ct, tx);
        if (inOld != inCopy)
        {
            throw new MoveRefusedException(
                $"{Old} holds {inOld} row(s) and the copy holds {inCopy}. Nothing was swapped. Run --prepare again. If the numbers stay apart, "
                + "the rows of a tenant this command did not visit are missing from the copy: with the tenant filter enforced it visits "
                + "the tenants the registry lists.");
        }
    }

    private static async Task<T> ScalarAsync<T>(
        NpgsqlConnection connection, string sql, CancellationToken ct, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        return (T)(await command.ExecuteScalarAsync(ct))!;
    }

    private async Task FinishAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        output.WriteLine($"swapped    {Old} is now partitioned by day. The unpartitioned table is kept as {Kept}.");
        await Execute(connection, $"analyze {Old}", ct);

        try
        {
            await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
            output.WriteLine("checked    The schema matches what this build declares.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.WriteLine(
                "warning    The schema check found a difference, which may or may not come from this move. "
                + $"Run db-assert to see it. {ex.Message.ReplaceLineEndings(" ")}");
        }
    }

    private async Task<int> AbortAsync(NpgsqlConnection connection, MoveState state, CancellationToken ct)
    {
        if (state.OldKind == "p")
        {
            output.WriteLine(
                $"already    {Old} is a partitioned table, so there is no prepare to remove. A finished move is undone with "
                + "migrations/6.0.0/rollback-webhook-deliveries-partition.sql.");
            return 0;
        }

        if (state.StageKind is null && !state.ProgressExists && !state.TriggerExists)
        {
            output.WriteLine("nothing    No prepare is in place. Nothing to remove.");
            return 0;
        }

        await WithLockRetryAsync("remove the trigger from the old table", async () =>
        {
            await using var tx = await connection.BeginTransactionAsync(ct);
            await Execute(connection, LockTimeoutSql(_options.SwapLockTimeout), ct, tx);
            await Execute(connection, DropAll, ct, tx);
            await tx.CommitAsync(ct);
        }, ct);

        output.WriteLine($"removed    The trigger, the copy {Stage} and its bookkeeping. {Old} was not touched.");
        return 0;
    }

    private async Task<int> StatusAsync(NpgsqlConnection connection, MoveState state, CancellationToken ct)
    {
        var supported = state.ServerVersion >= WebhookDeliveryPartitioning.MinimumServerVersionNumber;
        output.WriteLine(
            $"server     PostgreSQL version number {state.ServerVersion}: {(supported ? "14 or later, as the move needs" : "older than 14, the move refuses")}.");
        output.WriteLine(state.OldKind switch
        {
            null => $"table      {Old} does not exist.",
            "p" => $"table      {Old} is a partitioned table. The move is done or was never needed.",
            _ => $"table      {Old} is an ordinary table.",
        });

        if (state.KeptExists)
        {
            output.WriteLine($"kept       {Kept} exists.");
        }

        if (state.StageKind is not null)
        {
            var finished = state.ProgressExists && await HasMarkerAsync(connection, null, ct);
            output.WriteLine(
                $"prepare    {Stage} exists. The copy is {(finished ? "finished" : "not finished")}. "
                + $"The trigger on {Old} is {(state.TriggerExists ? "in place" : "missing")}.");
            output.WriteLine(
                $"estimate   {Old}: {await EstimateAsync(connection, Old, ct)} row(s), {Stage}: {await EstimateAsync(connection, Stage, ct)} row(s), "
                + "as the statistics collector last counted them.");
        }
        else
        {
            output.WriteLine("prepare    No prepare is in place.");
        }

        return 0;
    }

    private async Task<bool> HasMarkerAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(HasMarker, connection, tx);
        command.Parameters.AddWithValue("name", BackfillComplete);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<long> EstimateAsync(NpgsqlConnection connection, string table, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select coalesce((select sum(n_live_tup) from pg_stat_user_tables where relid = to_regclass(@name) "
            + "or relid in (select inhrelid from pg_inherits where inhparent = to_regclass(@name))), 0)::bigint",
            connection);
        command.Parameters.AddWithValue("name", table);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }
}
