using System.Data;
using barakoCMS.Core.Search;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Infrastructure.Services;
using Marten;
using Npgsql;

namespace barakoCMS.Infrastructure.Search;

/// <summary>
/// <c>search-signatures</c>: what the operator types to turn fast public search on, or to see where it
/// stands, and the exit code a deploy reads.
/// </summary>
internal static class SearchSignaturesCommand
{
    public const string Name = "search-signatures";

    /// <summary>The advisory lock one run holds, so a second is refused.</summary>
    public const long LockKey = 8_242_026_960L;

    private const string Usage =
        """
        search-signatures            install the signature tables if needed, then sign every entry that waits
        search-signatures --repair   first bring the signature rows back in step with the entries, then sign
        search-signatures --status   say what is there, change nothing

        Run db-migrate first. Run it as the owner of the content table or a superuser.
        Exit code 0 means the tables are ready or the status was read. Anything else is 1.
        """;

    private enum Mode
    {
        Fill,
        Repair,
        Status,
    }

    public static bool IsNamed(string[] args) => args.Length > 0 && args[0] == Name;

    /// <summary>Runs the command. <c>args</c> are the arguments after <c>search-signatures</c>.</summary>
    public static async Task<int> RunAsync(
        IDocumentStore store, IConfiguration configuration, string[] args, TextWriter output, CancellationToken ct)
    {
        var mode = args switch
        {
            [] => Mode.Fill,
            ["--repair"] => Mode.Repair,
            ["--status"] => Mode.Status,
            _ => (Mode?)null,
        };

        if (mode is null)
        {
            output.WriteLine(Usage);
            return 1;
        }

        try
        {
            await ListColumns.CheckAsync(store, ct);
            return mode == Mode.Status
                ? await StatusAsync(store, TenantPartitions.Enforced(configuration), output, ct)
                : await FillAsync(store, configuration, mode == Mode.Repair, output, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            output.WriteLine("stopped    what is signed stays. Run it again to carry on.");
            return 1;
        }
        catch (PostgresException ex) when (ex.SqlState
            is PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.RaiseException)
        {
            output.WriteLine($"refused    {ex.MessageText}");
            return 1;
        }
    }

    private static async Task<int> FillAsync(
        IDocumentStore store, IConfiguration configuration, bool repair, TextWriter output, CancellationToken ct)
    {
        if (!ListColumns.IsReady(store))
        {
            output.WriteLine("refused    the list columns are not there. Run db-migrate, then this. Nothing was changed.");
            return 1;
        }

        await using var lease = await AdvisoryLease.AcquireAsync(store, LockKey, ct);
        if (lease is null)
        {
            output.WriteLine("refused    another search-signatures is running on this database. Nothing was changed.");
            return 1;
        }

        if (lease.PoolerSuspected && AdvisoryLease.RefuseBehindPooler(configuration))
        {
            output.WriteLine($"refused    {AdvisoryLease.PoolerMessage(LockKey)}");
            return 1;
        }

        await InstallAsync(store, repair, output, ct);
        var partitions = await SearchSignatureFill.PartitionsAsync(
            store, TenantPartitions.Enforced(configuration), ct);
        long signed = 0;
        foreach (var partition in partitions)
        {
            signed += await SearchSignatureFill.FillAsync(store, partition, ct);
        }

        output.WriteLine($"signed     {signed}");
        await FinishAsync(store, ct);
        await CountAsync(store, partitions, output, ct);
        return await ReadinessAsync(store, output, ct) ? 0 : 1;
    }

    /// <summary>
    /// Installs when anything is missing or disabled, and rebuilds when asked to. Otherwise it takes no
    /// lock on the content table.
    /// </summary>
    private static async Task InstallAsync(IDocumentStore store, bool repair, TextWriter output, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        var install = (await SearchSignatures.InventoryAsync(connection, schema, ct)).Any(o => !o.Present);
        if (!install && !repair)
        {
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var sql = install ? SearchSignatures.InstallSql(schema) : $"SELECT {schema}.barako_search_sigs_rebuild();";
        // A large content table takes longer than a role's statement timeout allows.
        await using var command = new NpgsqlCommand($"SET LOCAL statement_timeout = 0;\n{sql}", connection, transaction)
        {
            CommandTimeout = 0,
        };
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        output.WriteLine(install
            ? "installed  tables, index, functions and triggers, with a row for every entry"
            : "repaired   the signature rows match the entries again");
    }

    /// <summary>Says the fill finished, then cleans up after its updates outside any transaction.</summary>
    private static async Task FinishAsync(IDocumentStore store, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using (var state = new NpgsqlCommand(
            $"insert into {schema}.{SearchSignatures.StateTable} (version) values (@version) on conflict do nothing",
            connection))
        {
            state.Parameters.AddWithValue("version", SearchSignature.Version);
            await state.ExecuteNonQueryAsync(ct);
        }

        await using var vacuum = new NpgsqlCommand($"VACUUM (ANALYZE) {schema}.{SearchSignatures.Table}", connection)
        {
            CommandTimeout = 0,
        };
        await vacuum.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> StatusAsync(
        IDocumentStore store, bool enforced, TextWriter output, CancellationToken ct)
    {
        List<(string Name, bool Present)> objects;
        await using (var connection = store.Storage.Database.CreateConnection())
        {
            await connection.OpenAsync(ct);
            objects = await SearchSignatures.InventoryAsync(connection, store.Options.DatabaseSchemaName, ct);
        }

        foreach (var (name, present) in objects)
        {
            output.WriteLine($"{(present ? "present" : "missing"),-11}{name}");
        }

        if (objects.Any(o => o.Present && o.Name == $"table {SearchSignatures.Table}"))
        {
            var partitions = await SearchSignatureFill.PartitionsAsync(store, enforced, ct);
            await CountAsync(store, partitions, output, ct);
        }

        await ReadinessAsync(store, output, ct);
        return 0;
    }

    private static async Task CountAsync(
        IDocumentStore store, IReadOnlyList<string> partitions, TextWriter output, CancellationToken ct)
    {
        foreach (var partition in partitions)
        {
            var counts = await SearchSignatureFill.CountAsync(store, partition, ct);
            if (counts.Entries > 0)
            {
                output.WriteLine(
                    $"tenant     {counts.Partition}: {counts.Entries} entries, "
                    + $"{counts.Unsigned} unsigned, {counts.Stale} stale");
            }
        }
    }

    private static async Task<bool> ReadinessAsync(IDocumentStore store, TextWriter output, CancellationToken ct)
    {
        var problems = await SearchSignatures.ProblemsAsync(store, ct);
        if (problems is null)
        {
            output.WriteLine("off        fast search is not installed. Run search-signatures to install it.");
            return false;
        }

        foreach (var problem in problems)
        {
            output.WriteLine($"off        {problem}");
        }

        if (problems.Count == 0)
        {
            output.WriteLine("ready      installed and filled");
            output.WriteLine(
                "note       rows are not compared with entries here. After a trigger was off, or a load by "
                + "logical replication, run search-signatures --repair.");
        }

        return problems.Count == 0;
    }
}
