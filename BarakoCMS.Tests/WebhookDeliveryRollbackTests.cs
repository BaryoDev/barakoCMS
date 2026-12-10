using barakoCMS.Infrastructure.Partitioning;
using FluentAssertions;
using JasperFx;
using Marten;
using Xunit;
using static BarakoCMS.Tests.PartitionTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// migrations/6.0.0/rollback-webhook-deliveries-partition.sql applied to a database the move changed. #622.
/// </summary>
/// <remarks>
/// The upgrade check applies the file only to a database that was never moved, where it does nothing.
/// Revert to see these red: take the row copy out of the kept table branch (rows written after the
/// move are lost), or the policy block (the enforcement case).
/// </remarks>
[Collection("Integration1")]
public class WebhookDeliveryRollbackTests(IntegrationTestFixture fixture)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string RollbackSql() =>
        File.ReadAllText(Path.Combine(RepoPaths.Root, "migrations", "6.0.0", "rollback-webhook-deliveries-partition.sql"));

    private static MoveOptions Fast() => new()
    {
        BatchSize = 2,
        PauseBetweenBatches = TimeSpan.Zero,
        RetryPause = TimeSpan.Zero,
        SwapLockTimeout = TimeSpan.FromSeconds(10),
        Clock = () => Now,
    };

    /// <summary>An ordinary table with deliveries, moved, then written to and deleted from the way the API would.</summary>
    private async Task<(Guid[] Ids, List<string> Rows)> MovedAndWrittenToAsync(MigrationScratchDatabase database)
    {
        var old = await AppliedStoreAsync(database.ConnectionString, partitioned: false);
        var ids = new List<Guid>();
        for (var age = 0; age < 6; age++)
        {
            ids.Add(await SeedAsync(old, Tenants[age % Tenants.Length], Now.AddDays(-age * 3)));
        }

        var output = new StringWriter();
        var move = new WebhookDeliveryMove(
            StoreFor(database.ConnectionString, partitioned: true, AutoCreate.CreateOnly),
            _ => Task.FromResult<IReadOnlyList<string>>(Tenants), false, output, Fast());
        (await move.RunAsync(MoveMode.Move, Ct)).Should().Be(0, output.ToString());

        await using var moved = StoreFor(database.ConnectionString, partitioned: true, AutoCreate.CreateOnly);
        ids.Add(await SeedAsync(moved, Tenants[1], Now));
        await using (var session = moved.LightweightSession(Tenants[0]))
        {
            session.Delete<barakoCMS.Models.WebhookDelivery>(ids[0]);
            await session.SaveChangesAsync(Ct);
        }

        var rows = await RowsAsync(database.ConnectionString, DeliveryTable);
        rows.Should().NotBeEmpty();
        return ([.. ids], rows);
    }

    private static async Task AssertOrdinaryAndCurrentAsync(string connectionString, bool rowLevelSecurity = false)
    {
        (await KindAsync(connectionString, DeliveryTable)).Should().Be("r");
        (await KindAsync(connectionString, Kept)).Should().BeNull("the kept table took the name back, or was never there");
        (await ScalarAsync<long>(connectionString, "select count(*) from pg_class where position('p622' in relname) > 0 or position('pre622' in relname) > 0"))
            .Should().Be(0);
        await using var store = StoreFor(connectionString, partitioned: false, AutoCreate.CreateOnly, rowLevelSecurity);
        var check = async () => await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await check.Should().NotThrowAsync("the ordinary declaration matches what the file left");
    }

    [Fact]
    public async Task With_the_kept_table_present_it_comes_back_with_the_rows_written_since_and_a_second_run_changes_nothing()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var (_, rows) = await MovedAndWrittenToAsync(database);

        await ExecuteAsync(database.ConnectionString, RollbackSql());

        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(rows);
        await AssertOrdinaryAndCurrentAsync(database.ConnectionString);
        var oid = await ScalarAsync<uint>(database.ConnectionString, $"select 'public.{DeliveryTable}'::regclass::oid");

        await ExecuteAsync(database.ConnectionString, RollbackSql());

        (await ScalarAsync<uint>(database.ConnectionString, $"select 'public.{DeliveryTable}'::regclass::oid")).Should().Be(oid);
        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(rows);
    }

    [Fact]
    public async Task With_the_kept_table_dropped_a_new_ordinary_table_is_built_with_every_row()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var (_, rows) = await MovedAndWrittenToAsync(database);
        await ExecuteAsync(database.ConnectionString, $"drop table public.{Kept}");

        await ExecuteAsync(database.ConnectionString, RollbackSql());

        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(rows);
        await AssertOrdinaryAndCurrentAsync(database.ConnectionString);
        await ExecuteAsync(database.ConnectionString, RollbackSql());
        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(rows);
    }

    [Fact]
    public async Task On_a_database_that_was_never_moved_it_changes_nothing()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var old = await AppliedStoreAsync(database.ConnectionString, partitioned: false);
        await SeedAsync(old, Tenants[1], Now);
        var rows = await RowsAsync(database.ConnectionString, DeliveryTable);
        rows.Should().NotBeEmpty();

        await ExecuteAsync(database.ConnectionString, RollbackSql());

        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(rows);
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task When_enforcement_was_turned_on_after_the_move_the_restored_table_has_the_policy_and_is_forced(bool keptTableKept)
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await MovedAndWrittenToAsync(database);
        await using (var enforcing = StoreFor(database.ConnectionString, partitioned: true, AutoCreate.CreateOnly, rowLevelSecurity: true))
        {
            await enforcing.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        }

        (await SecurityAsync(database.ConnectionString)).Should().Be("t|t|1", "the partitioned table carries the policy before the rollback");
        (await SecurityAsync(database.ConnectionString, Kept)).Should().Be("f|f|0", "the kept table is from before enforcement");
        if (!keptTableKept)
        {
            await ExecuteAsync(database.ConnectionString, $"drop table public.{Kept}");
        }

        await ExecuteAsync(database.ConnectionString, RollbackSql());

        (await SecurityAsync(database.ConnectionString)).Should().Be("t|t|1", "the restored table is enabled, has the policy and is forced");
        await AssertOrdinaryAndCurrentAsync(database.ConnectionString, rowLevelSecurity: true);
    }

    private static Task<string> SecurityAsync(string connectionString, string table = DeliveryTable) =>
        ScalarAsync<string>(
            connectionString,
            $"select c.relrowsecurity::text || '|' || c.relforcerowsecurity::text || '|' || "
          + $"(select count(*) from pg_policy p where p.polrelid = c.oid and p.polname = 'marten_tenant_isolation')::text "
          + $"from pg_class c where c.oid = 'public.{table}'::regclass")
            .ContinueWith(t => t.Result.Replace("true", "t").Replace("false", "f"), TaskScheduler.Default);
}
