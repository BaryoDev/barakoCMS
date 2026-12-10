using barakoCMS.Infrastructure.Partitioning;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.Extensions.Configuration;
using Xunit;
using static BarakoCMS.Tests.PartitionTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// <c>db-partition webhook-deliveries</c> on a database that already holds deliveries. #622.
/// </summary>
/// <remarks>
/// Each test seeds the table in its old shape, runs the move with a store that declares the
/// partitioned shape, and reads the catalog and the rows with a plain connection. Revert to see them
/// red: skip the trigger (the rows written while prepared are lost), skip the row count check (the
/// refused swap goes through), rename nothing (the kept table is missing), or let the command touch a
/// table that is already partitioned (the second run changes the table).
/// </remarks>
[Collection("Integration1")]
public class WebhookDeliveryMoveTests(IntegrationTestFixture fixture)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MoveOptions Fast(Func<int, CancellationToken, Task>? afterBatch = null, int? version = null) => new()
    {
        BatchSize = 2,
        PauseBetweenBatches = TimeSpan.Zero,
        RetryPause = TimeSpan.Zero,
        SwapLockTimeout = TimeSpan.FromSeconds(10),
        Clock = () => Now,
        AfterBatch = afterBatch,
        ServerVersionNumber = version,
    };

    private sealed record Seeded(DocumentStore Old, Guid[] Ids, Guid WithTicks);

    /// <summary>Nine rows over three tenants, from today to older than the move gives a partition, one with ticks finer than a microsecond.</summary>
    private static async Task<Seeded> SeedOldTableAsync(string connectionString)
    {
        var old = await AppliedStoreAsync(connectionString, partitioned: false);
        var ids = new List<Guid>();
        var ages = new[] { 0, 1, 2, 5, 9, 30, 600 };
        foreach (var (age, index) in ages.Select((a, i) => (a, i)))
        {
            ids.Add(await SeedAsync(old, Tenants[index % Tenants.Length], Now.AddDays(-age)));
        }

        var ticks = await SeedAsync(old, Tenants[1], Now.AddDays(-3).AddTicks(7));
        ids.Add(ticks);
        ids.Add(await SeedAsync(old, Tenants[2], Now.AddDays(-4)));
        return new Seeded(old, [.. ids], ticks);
    }

    private static WebhookDeliveryMove MoveOn(
        string connectionString, StringWriter output, MoveOptions options, bool enforced = false) =>
        new(StoreFor(connectionString, partitioned: true, AutoCreate.CreateOnly, rowLevelSecurity: enforced),
            _ => Task.FromResult<IReadOnlyList<string>>(Tenants), enforced, output, options);

    [Fact]
    public async Task Every_row_survives_with_the_same_content_and_the_old_table_is_kept()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var seeded = await SeedOldTableAsync(database.ConnectionString);
        var before = await RowsAsync(database.ConnectionString, DeliveryTable);
        var output = new StringWriter();

        var exit = await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct);

        exit.Should().Be(0, output.ToString());
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("p");
        (await KindAsync(database.ConnectionString, Kept)).Should().Be("r", "the old table stays for one release");
        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(before);
        (await RowsAsync(database.ConnectionString, Kept)).Should().Equal(before, "the kept table is the old one, untouched");
        (await PartitionOfAsync(database.ConnectionString, seeded.Ids[^1])).Should().EndWith(
            WebhookDeliveryPartitioning.WindowName(DeliveryTable, DateOnly.FromDateTime(Now.AddDays(-4).UtcDateTime)));
        (await PartitionOfAsync(database.ConnectionString, seeded.Ids[6])).Should().EndWith(
            WebhookDeliveryPartitioning.DefaultPartitionName, "a row older than the cap sits in DEFAULT");
        await AssertNoHelpersLeftAsync(database.ConnectionString);
    }

    [Fact]
    public async Task A_row_with_ticks_finer_than_a_microsecond_is_not_duplicated_by_the_next_save()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var seeded = await SeedOldTableAsync(database.ConnectionString);
        var output = new StringWriter();
        (await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct)).Should().Be(0, output.ToString());
        var count = await CountAsync(database.ConnectionString, DeliveryTable);

        await using var store = StoreFor(database.ConnectionString, partitioned: true, AutoCreate.CreateOnly);
        await using (var session = store.LightweightSession(Tenants[1]))
        {
            var delivery = (await session.LoadAsync<WebhookDelivery>(seeded.WithTicks, Ct))!;
            delivery.Url = "https://partition.test/changed";
            session.Store(delivery);
            await session.SaveChangesAsync(Ct);
        }

        (await CountAsync(database.ConnectionString, DeliveryTable)).Should().Be(
            count, "created_at in the copy matches what Marten writes, so the save updates the row");
    }

    [Fact]
    public async Task A_second_run_does_nothing_and_says_so()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await SeedOldTableAsync(database.ConnectionString);
        var first = new StringWriter();
        (await MoveOn(database.ConnectionString, first, Fast()).RunAsync(MoveMode.Move, Ct)).Should().Be(0, first.ToString());
        var oid = await ScalarAsync<uint>(database.ConnectionString, $"select to_regclass('public.{DeliveryTable}')::oid");
        var rows = await RowsAsync(database.ConnectionString, DeliveryTable);

        var output = new StringWriter();
        var exit = await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct);

        exit.Should().Be(0);
        output.ToString().Should().Contain("already").And.NotContain("copied");
        (await ScalarAsync<uint>(database.ConnectionString, $"select to_regclass('public.{DeliveryTable}')::oid")).Should().Be(oid);
        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(rows);
    }

    [Fact]
    public async Task Writes_made_while_the_copy_is_prepared_reach_it_whether_inserted_changed_or_deleted()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var seeded = await SeedOldTableAsync(database.ConnectionString);
        var prepared = new StringWriter();
        (await MoveOn(database.ConnectionString, prepared, Fast()).RunAsync(MoveMode.Prepare, Ct)).Should().Be(0, prepared.ToString());
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r", "a prepare swaps nothing");

        var added = await SeedAsync(seeded.Old, Tenants[1], Now);
        await using (var session = seeded.Old.LightweightSession(Tenants[2]))
        {
            var changed = (await session.LoadAsync<WebhookDelivery>(seeded.Ids[2], Ct))!;
            changed.Url = "https://partition.test/changed";
            session.Store(changed);
            session.Delete<WebhookDelivery>(seeded.Ids[8]);
            await session.SaveChangesAsync(Ct);
        }

        var expected = await RowsAsync(database.ConnectionString, DeliveryTable);
        var output = new StringWriter();
        (await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct)).Should().Be(0, output.ToString());

        var moved = await RowsAsync(database.ConnectionString, DeliveryTable);
        moved.Should().Equal(expected);
        moved.Should().Contain(r => r.Contains(added.ToString())).And.NotContain(r => r.Contains(seeded.Ids[8].ToString()));
        moved.Should().Contain(r => r.Contains("partition.test/changed"));
    }

    [Fact]
    public async Task A_run_stopped_half_way_through_the_copy_can_be_run_again()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await SeedOldTableAsync(database.ConnectionString);
        var before = await RowsAsync(database.ConnectionString, DeliveryTable);
        var stopped = new StringWriter();

        var firstExit = await MoveOn(
            database.ConnectionString, stopped,
            Fast(afterBatch: (batches, _) => batches >= 2 ? throw new OperationCanceledException() : Task.CompletedTask))
            .RunAsync(MoveMode.Move, Ct);

        firstExit.Should().Be(1);
        stopped.ToString().Should().Contain("cancelled");
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r", "nothing was swapped");
        (await CountAsync(database.ConnectionString, Stage)).Should().BeLessThan(before.Count);

        var output = new StringWriter();
        var exit = await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct);

        exit.Should().Be(0, output.ToString());
        output.ToString().Should().Contain("resuming");
        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(before);
    }

    [Fact]
    public async Task A_swap_that_finds_the_tables_apart_changes_nothing_and_the_next_run_goes_through()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var seeded = await SeedOldTableAsync(database.ConnectionString);
        var before = await RowsAsync(database.ConnectionString, DeliveryTable);
        var prepared = new StringWriter();
        (await MoveOn(database.ConnectionString, prepared, Fast()).RunAsync(MoveMode.Prepare, Ct)).Should().Be(0, prepared.ToString());
        await ExecuteAsync(database.ConnectionString, $"delete from public.{Stage} where id = '{seeded.Ids[0]}'");

        var refused = new StringWriter();
        var exit = await MoveOn(database.ConnectionString, refused, Fast()).RunAsync(MoveMode.Move, Ct);

        exit.Should().Be(1);
        refused.ToString().Should().Contain("Nothing was swapped");
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r");
        (await KindAsync(database.ConnectionString, Kept)).Should().BeNull("the rename was rolled back");
        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(before);

        await ExecuteAsync(
            database.ConnectionString,
            $"insert into public.{Stage} (tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type, created_at) "
          + $"select tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type, date_trunc('microseconds', (data ->> 'CreatedAt')::timestamptz) "
          + $"from public.{DeliveryTable} where id = '{seeded.Ids[0]}'");
        var output = new StringWriter();
        (await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct)).Should().Be(0, output.ToString());
        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(before);
    }

    [Fact]
    public async Task Below_PostgreSQL_14_the_command_refuses_and_changes_nothing()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await SeedOldTableAsync(database.ConnectionString);
        var output = new StringWriter();

        var exit = await MoveOn(database.ConnectionString, output, Fast(version: 130012)).RunAsync(MoveMode.Move, Ct);

        exit.Should().Be(1);
        output.ToString().Should().Contain("PostgreSQL 14");
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r");
        (await KindAsync(database.ConnectionString, Stage)).Should().BeNull("a refusal comes before any copy is made");
    }

    [Fact]
    public async Task A_kept_table_left_next_to_an_ordinary_one_makes_the_command_refuse()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await SeedOldTableAsync(database.ConnectionString);
        await ExecuteAsync(database.ConnectionString, $"create table public.{Kept} (id int)");
        var output = new StringWriter();

        var exit = await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct);

        exit.Should().Be(1);
        output.ToString().Should().Contain(Kept);
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r");
        (await KindAsync(database.ConnectionString, Stage)).Should().BeNull();
    }

    [Fact]
    public async Task The_command_refuses_when_the_setting_is_off_and_abort_removes_a_prepare_leaving_the_old_table()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await SeedOldTableAsync(database.ConnectionString);
        var before = await RowsAsync(database.ConnectionString, DeliveryTable);
        var store = StoreFor(database.ConnectionString, partitioned: true, AutoCreate.CreateOnly);
        var off = new ConfigurationBuilder().Build();
        var on = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [WebhookDeliveryPartitioning.EnabledKey] = "true" }).Build();

        var refused = new StringWriter();
        (await PartitionCommand.RunAsync(store, off, ["webhook-deliveries"], refused, Ct)).Should().Be(1);
        refused.ToString().Should().Contain("refused");
        (await KindAsync(database.ConnectionString, Stage)).Should().BeNull();

        var prepared = new StringWriter();
        (await PartitionCommand.RunAsync(store, on, ["webhook-deliveries", "--prepare"], prepared, Ct, Fast())).Should().Be(0, prepared.ToString());
        (await KindAsync(database.ConnectionString, Stage)).Should().Be("p");

        var aborted = new StringWriter();
        (await PartitionCommand.RunAsync(store, off, ["webhook-deliveries", "--abort"], aborted, Ct, Fast())).Should().Be(0, aborted.ToString());

        (await KindAsync(database.ConnectionString, Stage)).Should().BeNull();
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r");
        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(before);
        await AssertNoHelpersLeftAsync(database.ConnectionString);
    }

    private static async Task AssertNoHelpersLeftAsync(string connectionString)
    {
        (await ScalarAsync<long>(
            connectionString,
            "select count(*) from pg_class where position('p622' in relname) > 0"))
            .Should().Be(0, "the copy, its partitions and the bookkeeping tables are gone");
        (await ScalarAsync<long>(
            connectionString,
            "select count(*) from pg_trigger where not tgisinternal and tgrelid in "
          + "(select oid from pg_class where relname in ('mt_doc_webhook_deliveries', 'mt_doc_webhook_deliveries_pre622'))"))
            .Should().Be(0, "no trigger stays on either table");
    }
}
