using barakoCMS.Features.Tenants.TenantDocuments;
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
        before.Should().NotBeEmpty("a comparison of two empty tables proves nothing");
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
        await AssertIndexNamesMatchAFreshTableAsync(database.ConnectionString);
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
        rows.Should().NotBeEmpty();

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
        expected.Should().NotBeEmpty();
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
        before.Should().NotBeEmpty();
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
        before.Should().NotBeEmpty();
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
        before.Should().NotBeEmpty();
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

    [Fact]
    public async Task A_prepare_left_for_longer_than_the_windows_reach_is_repaired_and_the_swap_goes_through()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var seeded = await SeedOldTableAsync(database.ConnectionString);
        var early = Fast() with { Clock = () => Now.AddDays(-10) };
        var prepared = new StringWriter();
        (await MoveOn(database.ConnectionString, prepared, early).RunAsync(MoveMode.Prepare, Ct)).Should().Be(0, prepared.ToString());
        var today = new WebhookDelivery
        {
            Id = Guid.NewGuid(), WorkflowId = Guid.NewGuid(), Url = "https://partition.test/today", Event = "Published", CreatedAt = Now,
        };
        await using (var session = seeded.Old.LightweightSession(Tenants[1]))
        {
            session.Store(today);
            await session.SaveChangesAsync(Ct);
        }

        (await ScalarAsync<long>(
            database.ConnectionString,
            $"select count(*) from public.{Stage}_default where id = '{today.Id}'")).Should().Be(1,
                "the copy has no partition for today yet, so the trigger put the row in its DEFAULT partition");
        var expected = await RowsAsync(database.ConnectionString, DeliveryTable);
        expected.Should().NotBeEmpty();
        var output = new StringWriter();

        var exit = await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct);

        exit.Should().Be(0, output.ToString());
        output.ToString().Should().Contain("repaired");
        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Equal(expected);
        (await PartitionOfAsync(database.ConnectionString, today.Id)).Should().EndWith(
            WebhookDeliveryPartitioning.WindowName(DeliveryTable, DateOnly.FromDateTime(Now.UtcDateTime)));
    }

    [Fact]
    public async Task A_delivery_dated_in_the_year_one_stops_the_command_with_a_fixed_message_and_abort_cleans_up()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var seeded = await SeedOldTableAsync(database.ConnectionString);
        await SeedAsync(seeded.Old, Tenants[1], default);
        var output = new StringWriter();

        var exit = await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Prepare, Ct);

        exit.Should().Be(1);
        output.ToString().Should().Contain("failed").And.Contain("--abort").And.NotContain("0001", "a row's value is not echoed");
        (await TriggersOnAsync(database.ConnectionString, DeliveryTable)).Should().Be(1, "the trigger made before the failure stays, and the message says so");

        var aborted = new StringWriter();
        (await MoveOn(database.ConnectionString, aborted, Fast()).RunAsync(MoveMode.Abort, Ct)).Should().Be(0, aborted.ToString());

        (await TriggersOnAsync(database.ConnectionString, DeliveryTable)).Should().Be(0);
        (await KindAsync(database.ConnectionString, Stage)).Should().BeNull();
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r");
    }

    private static Task<long> TriggersOnAsync(string connectionString, string table) =>
        ScalarAsync<long>(
            connectionString,
            $"select count(*) from pg_trigger where not tgisinternal and tgrelid = 'public.{table}'::regclass");

    [Fact]
    public async Task A_row_deleted_while_prepared_is_not_brought_back_by_a_stale_copy_of_it()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var seeded = await SeedOldTableAsync(database.ConnectionString);
        var prepared = new StringWriter();
        (await MoveOn(database.ConnectionString, prepared, Fast()).RunAsync(MoveMode.Prepare, Ct)).Should().Be(0, prepared.ToString());
        var doomed = seeded.Ids[3];
        await ExecuteAsync(database.ConnectionString, $"create table public.pt_stale as select * from public.{DeliveryTable} where id = '{doomed}'");
        await using (var session = seeded.Old.LightweightSession(Tenants[0]))
        {
            session.Delete<WebhookDelivery>(doomed);
            await session.SaveChangesAsync(Ct);
        }

        (await CountAsync(database.ConnectionString, "mt_webhook_deliveries_move_deletes")).Should().Be(1, "the delete is noted");
        await ExecuteAsync(
            database.ConnectionString,
            $"insert into public.{Stage} (tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type, created_at) "
          + "select tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type, date_trunc('microseconds', (data ->> 'CreatedAt')::timestamptz) from public.pt_stale");
        var expected = await RowsAsync(database.ConnectionString, DeliveryTable);
        expected.Should().NotBeEmpty();
        var output = new StringWriter();

        var exit = await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct);

        exit.Should().Be(0, output.ToString());
        var moved = await RowsAsync(database.ConnectionString, DeliveryTable);
        moved.Should().Equal(expected);
        moved.Should().NotContain(r => r.Contains(doomed.ToString()), "the swap applied the noted delete to the stale row");
    }

    [Fact]
    public async Task A_row_deleted_and_stored_again_while_prepared_is_in_the_moved_table()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        var seeded = await SeedOldTableAsync(database.ConnectionString);
        var prepared = new StringWriter();
        (await MoveOn(database.ConnectionString, prepared, Fast()).RunAsync(MoveMode.Prepare, Ct)).Should().Be(0, prepared.ToString());
        var id = seeded.Ids[4];
        await using (var session = seeded.Old.LightweightSession(Tenants[1]))
        {
            session.Delete<WebhookDelivery>(id);
            await session.SaveChangesAsync(Ct);
        }

        await using (var session = seeded.Old.LightweightSession(Tenants[1]))
        {
            session.Store(new WebhookDelivery { Id = id, WorkflowId = Guid.NewGuid(), Url = "https://partition.test/back", Event = "Published", CreatedAt = Now });
            await session.SaveChangesAsync(Ct);
        }

        (await CountAsync(database.ConnectionString, "mt_webhook_deliveries_move_deletes")).Should().Be(0, "storing the id again clears the note");
        var output = new StringWriter();
        (await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct)).Should().Be(0, output.ToString());

        (await RowsAsync(database.ConnectionString, DeliveryTable)).Should().Contain(r => r.Contains(id.ToString()) && r.Contains("partition.test/back"));
    }

    [Fact]
    public async Task A_tenant_erase_after_the_move_reaches_the_kept_table()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await SeedOldTableAsync(database.ConnectionString);
        var output = new StringWriter();
        (await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct)).Should().Be(0, output.ToString());
        (await ScalarAsync<long>(database.ConnectionString, $"select count(*) from public.{Kept} where tenant_id = '{Tenants[1]}'"))
            .Should().BeGreaterThan(0, "the tenant has rows in the kept table before the erase");
        await using var store = StoreFor(database.ConnectionString, partitioned: true, AutoCreate.CreateOnly);
        var catalog = new TenantDocumentCatalog();
        CoreTenantDocuments.Declare(catalog, jobsOnWolverine: false);
        var source = catalog.InventoryOf(store.Options, TenantModuleState.None).Sources
            .Single(x => x.Name == CoreTenantDocuments.KeptDeliveriesTablePrefix + "*");

        (await source.CountAsync(store, Tenants[1], Ct)).Should().BeGreaterThan(0);
        while (await source.EraseBatchAsync(store, Tenants[1], 100, Ct) > 0)
        {
        }

        (await ScalarAsync<long>(database.ConnectionString, $"select count(*) from public.{Kept} where tenant_id = '{Tenants[1]}'")).Should().Be(0);
        (await ScalarAsync<long>(database.ConnectionString, $"select count(*) from public.{Kept} where tenant_id = '{Tenants[2]}'"))
            .Should().BeGreaterThan(0, "another tenant's rows stay");
    }

    [Fact]
    public void The_prefix_the_tenant_walker_uses_for_the_kept_table_is_the_start_of_its_name()
    {
        Kept.Should().StartWith(CoreTenantDocuments.KeptDeliveriesTablePrefix);
        Kept[CoreTenantDocuments.KeptDeliveriesTablePrefix.Length..].Should().MatchRegex("^[0-9]+$");
    }

    private async Task AssertIndexNamesMatchAFreshTableAsync(string moved)
    {
        await using var fresh = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(fresh.ConnectionString, partitioned: true);
        const string defaultIndexes =
            "select string_agg(c.relname, ',' order by c.relname) from pg_index x join pg_class c on c.oid = x.indexrelid "
          + "where x.indrelid = 'public.mt_doc_webhook_deliveries_default'::regclass";
        const string mismatched =
            "select count(*) from pg_inherits i join pg_index x on x.indrelid = i.inhrelid "
          + "join pg_class c on c.oid = x.indexrelid join pg_class p on p.oid = i.inhrelid "
          + "where i.inhparent = 'public.mt_doc_webhook_deliveries'::regclass and left(c.relname, length(p.relname) + 1) <> p.relname || '_'";

        (await ScalarAsync<string>(moved, defaultIndexes)).Should().Be(await ScalarAsync<string>(fresh.ConnectionString, defaultIndexes));
        (await ScalarAsync<long>(moved, mismatched)).Should().Be(0, "every partition index is named from its partition, as on a fresh table");
    }

    [Fact]
    public async Task A_second_command_stops_while_another_holds_the_lock_and_changes_nothing()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await SeedOldTableAsync(database.ConnectionString);
        await using var holder = new Npgsql.NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync(Ct);
        await using (var hold = new Npgsql.NpgsqlCommand("select pg_advisory_lock(@key)", holder))
        {
            hold.Parameters.AddWithValue("key", WebhookDeliveryMove.LockKey);
            await hold.ExecuteScalarAsync(Ct);
        }

        var output = new StringWriter();
        var exit = await MoveOn(database.ConnectionString, output, Fast()).RunAsync(MoveMode.Move, Ct);

        exit.Should().Be(1);
        output.ToString().Should().Contain("Another db-partition run holds the lock");
        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r");
        (await KindAsync(database.ConnectionString, Stage)).Should().BeNull("the second command made no copy");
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
