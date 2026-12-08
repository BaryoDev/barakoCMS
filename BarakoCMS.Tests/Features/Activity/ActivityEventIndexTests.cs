using barakoCMS.Features.Activity;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests.Features.Activity;

/// <summary>
/// The activity feed reads content events of one tenant by time. mt_events had no index on the
/// timestamp, so the read scanned the tenant's events. migrations/5.6.1/event-tenant-timestamp-index.sql
/// adds one, and the two query shapes the feed uses have to be ones Postgres can walk it with.
/// </summary>
/// <remarks>
/// The plan is read from the SQL Marten generates for the feed's own query shapes, run against a
/// private copy of mt_events in a scratch schema (see <see cref="ScratchTable"/>). The copy gets the
/// indexes the shared table has, the file under test builds the one this class is about, and the test
/// seeds the rows. So the plan depends on what the test seeds and on nothing an earlier test left in
/// the shared table, and the tests that read plans change nothing shared. Sequential scans are
/// switched off for the session that explains, so a small table shows which index the planner would
/// choose and not that a scan is cheap.
/// </remarks>
[Collection("Integration1")]
public class ActivityEventIndexTests
{
    private const string IndexName = "mt_events_idx_tenant_timestamp";
    private const string TableName = "mt_events";
    private const string Tenant = "plan-check";
    private const string OtherTenant = "plan-other";

    // Marten's own indexes on mt_events: the key on the sequence, and the stream key with the tenant.
    private static readonly string[] MartenIndexes = ["pkey_mt_events_seq_id", "pk_mt_events_stream_and_version"];

    private readonly IntegrationTestFixture _fixture;

    public ActivityEventIndexTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    [Fact]
    public async Task The_newest_first_read_of_a_seeded_tenant_uses_the_tenant_timestamp_index()
    {
        await using var copy = await PrepareAsync();

        await using var session = Store.QuerySession(Tenant);
        var query = ActivitySources.NewestFirst(
            session.Events.QueryAllRawEvents(), DateTimeOffset.UtcNow - TimeSpan.FromDays(400), 50);

        var plan = await copy.ExplainAsync(query.ToCommand());

        plan.Should().Contain(IndexName, "the tenant filter, the timestamp bound and the order are what the index is on");
    }

    [Fact]
    public async Task The_read_after_an_old_cursor_uses_the_tenant_timestamp_index()
    {
        await using var copy = await PrepareAsync();

        await using var session = Store.QuerySession(Tenant);
        var cursor = new ActivityCursor(DateTimeOffset.UtcNow - TimeSpan.FromDays(400), ActivitySource.Events, Guid.NewGuid(), 1);
        var query = ActivitySources.OldestAfter(session.Events.QueryAllRawEvents(), cursor, 1, 50);

        var plan = await copy.ExplainAsync(query.ToCommand());

        plan.Should().Contain(IndexName);

        // Naming the index is not enough: the tenant condition alone can pick it. Postgres 16 prints the
        // plan for this query as
        //   Index Cond: ((tenant_id = '...'::text) AND ("timestamp" >= '...'::timestamp with time zone))
        //   Filter: (("timestamp" > '...'::timestamp with time zone) OR (seq_id > '1'::bigint))
        // so the plain range the `e.Timestamp >= at` conjunct adds is an Index Cond, and the OR next to it
        // is a Filter. "timestamp" is the real mt_events column (Marten stores it as timestamptz, not in
        // the json), and it is quoted because timestamp is a type name. Without VERBOSE the column has no
        // table prefix. A Seq Scan prints no Index Cond line at all, and a Filter line is not read.
        var indexConds = plan.Split('\n').Where(l => l.Contains("Index Cond:")).ToList();
        indexConds.Should().NotBeEmpty("the plan walks the index");
        indexConds.Should().Contain(
            l => System.Text.RegularExpressions.Regex.IsMatch(
                l, "\\(([A-Za-z_]+\\.)?\"timestamp\" >= '[^']+'::timestamp with time zone\\)"),
            "the timestamp bound is part of the index condition, not left to a filter");
    }

    [Fact]
    public async Task Without_the_index_the_same_read_does_not_name_it()
    {
        await using var copy = await PrepareAsync(withIndex: false);

        await using var session = Store.QuerySession(Tenant);
        var query = ActivitySources.NewestFirst(
            session.Events.QueryAllRawEvents(), DateTimeOffset.UtcNow - TimeSpan.FromDays(400), 50);

        var plan = await copy.ExplainAsync(query.ToCommand());

        plan.Should().NotBeEmpty();
        plan.Should().NotContain(IndexName, "this is the control: the plan above names the index because the file built it");
        plan.Should().Contain("Sort Key:", "without the index the rows have to be sorted by time, which the index makes unnecessary");
    }

    [Fact]
    public async Task The_migration_can_run_twice_and_the_rollback_drops_the_index()
    {
        await using var copy = await CreateCopyAsync();
        var migrate = await ScopedMigrationAsync("event-tenant-timestamp-index.sql", copy.Schema);
        var rollback = await ScopedMigrationAsync("rollback-event-tenant-timestamp-index.sql", copy.Schema);

        (await copy.IndexesAsync()).Should().NotContainKey(IndexName);

        await ScratchTable.ExecuteAsync(copy.Connection, migrate);
        await ScratchTable.ExecuteAsync(copy.Connection, migrate);
        var built = await copy.IndexesAsync();
        built.Should().ContainKey(IndexName);
        built[IndexName].Should().EndWith("USING btree (tenant_id, \"timestamp\", seq_id)");

        await ScratchTable.ExecuteAsync(copy.Connection, rollback);
        await ScratchTable.ExecuteAsync(copy.Connection, rollback);
        (await copy.IndexesAsync()).Should().NotContainKey(IndexName);

        await ScratchTable.ExecuteAsync(copy.Connection, migrate);
        (await copy.IndexesAsync()).Should().ContainKey(IndexName);
    }

    // This one uses the shared database on purpose: the delta is Marten's own check of the whole
    // schema, and it cannot look at a copy. It needs the index on public.mt_events, so it applies the
    // migration file (safe to run twice) and takes the index off again only if it put it there.
    [Fact]
    public async Task The_schema_delta_does_not_drop_the_index_once_the_migration_is_applied()
    {
        Store.Options.Events.IgnoredIndexes.Should().Contain(IndexName);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        var existed = (await ScratchTable.IndexDefinitionsAsync(connection, "public", TableName)).ContainsKey(IndexName);
        try
        {
            await ScratchTable.ExecuteAsync(connection, await MigrationAsync("event-tenant-timestamp-index.sql"));
            (await ScratchTable.IndexDefinitionsAsync(connection, "public", TableName)).Should().ContainKey(IndexName);

            // The same check db-assert makes. Before the ignore, the delta held
            // "drop index if exists public.mt_events_idx_tenant_timestamp".
            // Throws with the delta in its message when the database differs from the configuration.
            await Store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        }
        finally
        {
            if (!existed) await ScratchTable.ExecuteAsync(connection, await MigrationAsync("rollback-event-tenant-timestamp-index.sql"));
        }
    }

    /// <summary>
    /// An open copy of mt_events with Marten's own indexes and no rows. Nothing about it is shared,
    /// so it is dropped with its schema.
    /// </summary>
    private async Task<EventCopy> CreateCopyAsync()
    {
        var connection = new NpgsqlConnection(_fixture.ConnectionString);
        var copy = new EventCopy(connection, ScratchTable.NewSchema("event_plan"));
        try
        {
            await connection.OpenAsync(Ct);
            await ScratchTable.CreateAsync(connection, copy.Schema, TableName);

            // What the copy has to carry for mt_events. Its other parts do not matter for the rows the
            // test seeds. seq_id has no default (Marten's append function takes it from
            // public.mt_events_sequence), so the seed gives it. The foreign key to mt_streams is not
            // copied, so an event needs no stream row. Nothing here is partitioned (no archive
            // partitioning is configured), so a plain table is the same shape. The index this class
            // is about is left to the file under test, and not read from the shared table, which only
            // has it when an earlier test or a migration put it there.
            await ScratchTable.CopyIndexesAsync(connection, copy.Schema, TableName, MartenIndexes, except: [IndexName]);
            return copy;
        }
        catch
        {
            await copy.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// A copy in the state the plan tests read: the migration file applied or not, the rows seeded in
    /// one fixed order, statistics current and sequential scans off.
    /// </summary>
    private async Task<EventCopy> PrepareAsync(bool withIndex = true)
    {
        var copy = await CreateCopyAsync();
        try
        {
            if (withIndex)
            {
                await ScratchTable.ExecuteAsync(copy.Connection, await ScopedMigrationAsync("event-tenant-timestamp-index.sql", copy.Schema));
                (await copy.IndexesAsync()).Should().ContainKey(IndexName, "the file under test has to build the index the plan reads");
            }

            // Four thousand events in sequence order, a minute apart, all inside the feed's window.
            // Every fourth one belongs to the second tenant, so tenants are mixed through the heap the
            // way writes from several tenants are, and the tenant filter has rows to leave out. The
            // order is fixed so every run reads the same table. Each event has its own stream.
            await ScratchTable.ExecuteAsync(copy.Connection,
                $"INSERT INTO {copy.Table} (seq_id, id, stream_id, version, data, type, \"timestamp\", tenant_id) " +
                "SELECT n, md5('plan-event-' || n)::uuid, md5('plan-stream-' || n)::uuid, 1, '{}'::jsonb, 'content_created', " +
                "now() - interval '30 days' + n * interval '1 minute', " +
                $"CASE WHEN n % 4 = 0 THEN '{OtherTenant}' ELSE '{Tenant}' END " +
                "FROM generate_series(1, 4000) AS n");
            await ScratchTable.ExecuteAsync(copy.Connection, $"ANALYZE {copy.Table}");
            await ScratchTable.ExecuteAsync(copy.Connection, "SET enable_seqscan = off");
            return copy;
        }
        catch
        {
            await copy.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// The migration file with its table moved into the copy. The index lives in the table's schema, so
    /// it moves with it.
    /// </summary>
    private static async Task<string> ScopedMigrationAsync(string file, string scratch)
    {
        var sql = (await MigrationAsync(file)).Replace($"public.{TableName}", $"{scratch}.{TableName}");
        var statements = string.Join('\n', sql.Split('\n').Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)));
        statements.Should().Contain($"{scratch}.{TableName}", "the file should name public.{0}, so the copy takes its place", TableName);
        // Any spelling of the schema: public., PUBLIC., "public". and the like.
        System.Text.RegularExpressions.Regex.IsMatch(
            statements, "\"?\\bpublic\"?\\s*\\.", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Should().BeFalse("no statement of the file may reach the shared table");
        return sql;
    }

    private static async Task<string> MigrationAsync(string file) =>
        await File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "migrations", "5.6.1", file), CancellationToken.None);

    private sealed class EventCopy(NpgsqlConnection connection, string schema) : IAsyncDisposable
    {
        public NpgsqlConnection Connection => connection;
        public string Schema => schema;
        public string Table => $"{schema}.{TableName}";

        public async Task<SortedDictionary<string, string>> IndexesAsync() =>
            await ScratchTable.IndexDefinitionsAsync(connection, schema, TableName);

        /// <summary>
        /// EXPLAINs a query Marten built, with its table moved from public into the copy. The text has
        /// to name public.mt_events, or the plan would be of something else.
        /// </summary>
        public async Task<string> ExplainAsync(NpgsqlCommand command)
        {
            command.CommandText.Should().Contain($"public.{TableName}", "the query should read the event table");
            command.CommandText = "EXPLAIN " + command.CommandText.Replace($"public.{TableName}", Table);
            command.Connection = connection;

            var lines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct)) lines.Add(reader.GetString(0));
            return string.Join('\n', lines);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (connection.State == System.Data.ConnectionState.Open)
                {
                    await ScratchTable.ExecuteAsync(connection, $"DROP SCHEMA IF EXISTS {schema} CASCADE");
                }
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
            {
                // The database is a throwaway container. A failed drop must not hide the test's failure.
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }
}
