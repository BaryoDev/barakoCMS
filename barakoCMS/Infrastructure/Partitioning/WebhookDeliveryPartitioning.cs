using System.Globalization;
using System.Text.RegularExpressions;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace barakoCMS.Infrastructure.Partitioning;

/// <summary>
/// Whether the webhook delivery table is split into one partition per day, what that table is
/// called, and how the day partitions are made (#622).
/// </summary>
/// <remarks>
/// Off unless <see cref="EnabledKey"/> is set. A host that does not set it declares the table as it
/// always has, and start makes no schema change. An existing database is moved by
/// <c>db-partition webhook-deliveries</c> (see <see cref="WebhookDeliveryMove"/>), never by start:
/// Marten under <c>CreateOnly</c> refuses to boot on a table that does not match the declaration.
///
/// Marten owns the parent, its key and its DEFAULT partition. This code owns the day partitions:
/// the declaration is <c>ByExternallyManagedRangePartitions</c>, which Marten declares and checks
/// but leaves alone. Every name and every date that reaches SQL here is a constant or a
/// <see cref="DateOnly"/>, never a tenant handle or a setting.
/// </remarks>
internal static partial class WebhookDeliveryPartitioning
{
    public const string EnabledKey = "Webhooks:Partitioning:Enabled";

    /// <summary>Marten and the move command name this schema only. The ledger and the shipped files say the same.</summary>
    public const string Schema = "public";

    public const string TableName = "mt_doc_webhook_deliveries";

    /// <summary>The partition Marten creates with the parent, and the one a row with no day partition lands in.</summary>
    public const string DefaultPartitionName = "mt_doc_webhook_deliveries_default";

    /// <summary>The unpartitioned table, kept by the move for one release.</summary>
    public const string KeptTableName = "mt_doc_webhook_deliveries_pre622";

    /// <summary>PostgreSQL 14 is the floor: it is the first release with DETACH PARTITION CONCURRENTLY.</summary>
    public const int MinimumServerVersionNumber = 140000;

    /// <summary>Day partitions made ahead of today, so a write has one waiting.</summary>
    public const int WindowsAhead = 7;

    /// <summary>
    /// The most day partitions the move makes behind the newest row. A row older than that goes to the
    /// DEFAULT partition, so a table with no retention and years of rows does not get a thousand partitions.
    /// </summary>
    public const int MaxWindowsBack = 400;

    /// <summary>Day partitions made behind today, for a node whose clock runs slow.</summary>
    public const int WindowsBehind = 1;

    /// <summary>The policy name Marten gives the tenant filter on a conjoined table.</summary>
    internal const string TenantPolicyName = "marten_tenant_isolation";

    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue(EnabledKey, false);

    /// <summary>
    /// The one declaration of the delivery document, shared by the host and by the tests. With
    /// <paramref name="partitioned"/> false it is the declaration the table has always had.
    /// </summary>
    public static void MapDocument(StoreOptions options, bool partitioned)
    {
        var mapping = options.Schema.For<WebhookDelivery>()
            .MultiTenanted()
            .DocumentAlias("webhook_deliveries")
            .Index(x => x.WorkflowId)
            .Index(x => x.CreatedAt);

        if (partitioned)
        {
            mapping.PartitionOn(x => x.CreatedAt, p => p.ByExternallyManagedRangePartitions());
        }
    }

    /// <summary>The name of the partition for one day: the table's name, <c>_p</c>, then the date as eight digits.</summary>
    public static string WindowName(string table, DateOnly day)
    {
        RequireName(table);
        return $"{table}_p{day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
    }

    /// <summary>The statement that makes the partition for one day, doing nothing when it exists.</summary>
    public static string CreateWindowSql(string table, DateOnly day)
    {
        var from = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"create table if not exists {Schema}.{WindowName(table, day)} partition of {Schema}.{table} "
            + $"for values from ('{from} 00:00:00+00') to ('{to} 00:00:00+00')";
    }

    /// <summary>
    /// Gives each partition of <paramref name="table"/> that lacks it the tenant policy the parent
    /// has, copied from the parent's own definition. Does nothing when the parent has none, which
    /// is a database with tenant enforcement off.
    /// </summary>
    /// <remarks>
    /// Row level security is enabled on a partition and not forced. A query through the parent is
    /// filtered by the parent's policy whatever a partition says. A role that is not the owner and
    /// reads a partition directly is filtered by this one. The owner is the application, and the
    /// maintenance that has to look inside one partition, such as dropping an expired day, runs as
    /// the owner without a tenant to name.
    /// </remarks>
    public static string CopyTenantPolicyToPartitionsSql(string table)
    {
        RequireName(table);
        return $$"""
            do $do$
            declare
                part record;
                using_expr text;
                check_expr text;
            begin
                select pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid)
                    into using_expr, check_expr
                    from pg_policy p
                    where p.polrelid = '{{Schema}}.{{table}}'::regclass and p.polname = '{{TenantPolicyName}}';
                if using_expr is null then
                    return;
                end if;
                for part in
                    select c.oid::regclass as rel
                    from pg_inherits i
                    join pg_class c on c.oid = i.inhrelid
                    where i.inhparent = '{{Schema}}.{{table}}'::regclass
                      and not exists (
                          select 1 from pg_policy pp
                          where pp.polrelid = c.oid and pp.polname = '{{TenantPolicyName}}')
                loop
                    execute format('alter table %s enable row level security', part.rel);
                    execute format('create policy {{TenantPolicyName}} on %s using (%s) with check (%s)',
                        part.rel, using_expr, check_expr);
                end loop;
            end
            $do$
            """;
    }

    /// <summary>
    /// Makes the day partitions from <paramref name="first"/> to <paramref name="last"/>, then gives
    /// them the tenant policy when the parent has one. Safe to run again, and from two nodes at once.
    /// </summary>
    /// <remarks>
    /// PostgreSQL refuses a partition for a range the DEFAULT partition already holds rows in
    /// (23514). That day is reported in <see cref="WindowReport.BlockedDays"/> and the rest are made:
    /// the rows have to be moved out of the DEFAULT partition first.
    /// </remarks>
    public static async Task<WindowReport> EnsureWindowsAsync(
        NpgsqlConnection connection, string table, DateOnly first, DateOnly last, CancellationToken ct)
    {
        RequireName(table);
        var blocked = new List<DateOnly>();

        // A partition made while a long transaction holds the parent would queue every reader of the
        // parent behind it. The next pass tries again.
        await ExecuteAsync(connection, "set lock_timeout = '2s'", ct);
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            try
            {
                await ExecuteAsync(connection, CreateWindowSql(table, day), ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateTable)
            {
                // Another node made it between the check and the create.
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
            {
                blocked.Add(day);
            }
        }

        await ExecuteAsync(connection, CopyTenantPolicyToPartitionsSql(table), ct);
        await ExecuteAsync(connection, "reset lock_timeout", ct);
        return new WindowReport(blocked);
    }

    /// <summary>The days from <see cref="WindowsBehind"/> before <paramref name="now"/> to <see cref="WindowsAhead"/> after it, in UTC.</summary>
    public static async Task<WindowReport> EnsureCurrentWindowsAsync(
        IDocumentStore store, DateTimeOffset now, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        return await EnsureWindowsAsync(connection, TableName, today.AddDays(-WindowsBehind), today.AddDays(WindowsAhead), ct);
    }

    /// <summary>
    /// Makes the day partitions for the days around <paramref name="now"/> and says so when a day
    /// could not get one or the DEFAULT partition holds rows. Run at start and every hour.
    /// </summary>
    public static async Task MaintainAsync(IDocumentStore store, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        var report = await EnsureCurrentWindowsAsync(store, now, ct);
        if (report.BlockedDays.Count > 0)
        {
            logger.LogWarning(
                "No partition could be made for {Days} of the webhook deliveries: the DEFAULT partition already holds rows for them. "
                + "Move those rows out of {Default} and the next pass makes the partition.",
                string.Join(", ", report.BlockedDays), DefaultPartitionName);
        }

        var inDefault = await DefaultPartitionRowEstimateAsync(store, ct);
        if (inDefault > 0)
        {
            logger.LogWarning(
                "About {Count} webhook delivery row(s) sit in the DEFAULT partition, which holds rows no day partition covers. "
                + "Retention does not drop it.",
                inDefault);
        }
    }

    /// <summary>
    /// What the DEFAULT partition holds, as the statistics collector last counted it. A count of the
    /// partition would have to name a tenant on a database that enforces the tenant filter.
    /// </summary>
    public static async Task<long> DefaultPartitionRowEstimateAsync(IDocumentStore store, CancellationToken ct)
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            $"select coalesce((select n_live_tup from pg_stat_user_tables where relid = to_regclass('{Schema}.{DefaultPartitionName}')), 0)",
            connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Refuses a start that would run against a database this build cannot serve: the setting is on
    /// and the server is older than PostgreSQL 14, or the table is still the unpartitioned one.
    /// Reads two catalog values and changes nothing. Does nothing at all when the setting is off.
    /// </summary>
    public static async Task AssertReadyAsync(IConfiguration configuration, IDocumentStore store, CancellationToken ct = default)
    {
        if (!IsEnabled(configuration))
        {
            return;
        }

        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);

        var version = await ScalarAsync<int>(connection, "select current_setting('server_version_num')::int", ct);
        if (version < MinimumServerVersionNumber)
        {
            throw new InvalidOperationException(
                $"{EnabledKey} is on, and this PostgreSQL server is version number {version}. Partitioning the webhook "
                + "deliveries needs PostgreSQL 14 or later. Turn the setting off or move to a newer server.");
        }

        var kind = await ScalarAsync<string?>(
            connection,
            $"select (select relkind::text from pg_class where oid = to_regclass('{Schema}.{TableName}'))",
            ct);
        if (kind == "r")
        {
            throw new InvalidOperationException(
                $"{EnabledKey} is on, and {Schema}.{TableName} is not partitioned yet. Stop the API and run "
                + "'db-partition webhook-deliveries' with this setting on, then start again. docs/migrations.md has the steps.");
        }
    }

    internal static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? default! : (T)value;
    }

    /// <summary>Only the lower case letters, digits and underscores a table name here is made of.</summary>
    private static void RequireName(string name)
    {
        if (!SafeName().IsMatch(name))
        {
            throw new ArgumentException($"'{name}' is not a table name this code makes.", nameof(name));
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeName();
}

/// <summary>What <see cref="WebhookDeliveryPartitioning.EnsureWindowsAsync"/> could not make.</summary>
/// <param name="BlockedDays">Days PostgreSQL refused because the DEFAULT partition already holds rows for them.</param>
internal sealed record WindowReport(IReadOnlyList<DateOnly> BlockedDays);
