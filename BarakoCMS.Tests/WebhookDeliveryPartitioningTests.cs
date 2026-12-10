using barakoCMS.Infrastructure.Partitioning;
using barakoCMS.Infrastructure.Retention;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql.Tables;
using Xunit;
using static BarakoCMS.Tests.PartitionTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// The webhook delivery table with Webhooks:Partitioning:Enabled off and on, on a database of its
/// own so the table can be made in either shape. #622.
/// </summary>
/// <remarks>
/// Each test names the rule it holds. Revert to see them red: make <c>MapDocument</c> partition
/// whatever the flag says (the off tests), drop the <c>PartitionOn</c> call (the on tests), or drop
/// the <c>AssertReadyAsync</c> checks (the refusal tests).
/// </remarks>
[Collection("Integration1")]
public class WebhookDeliveryPartitioningTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IConfiguration Setting(bool? enabled) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(enabled is null
                ? []
                : new Dictionary<string, string?> { [WebhookDeliveryPartitioning.EnabledKey] = enabled.Value ? "true" : "false" })
            .Build();

    private static string CreateStatement(bool partitioned)
    {
        var store = StoreFor("Host=127.0.0.1;Database=never_opened", partitioned);
        var table = store.Options.Storage.FindFeature(typeof(WebhookDelivery)).Objects.OfType<Table>().Single();
        using var writer = new StringWriter();
        table.WriteCreateStatement(new Weasel.Postgresql.PostgresqlMigrator(), writer);
        return writer.ToString();
    }

    [Fact]
    public void With_the_setting_off_the_declaration_is_the_one_the_table_always_had()
    {
        var off = CreateStatement(partitioned: false);

        off.Should().NotContainEquivalentOf("partition by");
        off.Should().NotContain("created_at timestamp", "the duplicated column exists only on the partitioned shape");
        off.Should().NotContain(WebhookDeliveryPartitioning.DefaultPartitionName);
        CreateStatement(partitioned: true).Should().ContainEquivalentOf("partition by range");
        WebhookDeliveryPartitioning.IsEnabled(Setting(null)).Should().BeFalse("a host that does not set it is off");
    }

    [Fact]
    public async Task The_host_the_suite_runs_leaves_the_table_ordinary_and_makes_no_partition()
    {
        using (var scope = fixture.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<WebhookDelivery>(Guid.NewGuid(), Ct);
        }

        (await KindAsync(fixture.ConnectionString, DeliveryTable)).Should().Be("r", "the setting is not set for this host");
        (await ScalarAsync<long>(
            fixture.ConnectionString,
            "select count(*) from pg_class where relname like 'mt_doc_webhook_deliveries%' and relname <> 'mt_doc_webhook_deliveries' "
          + "and relname not like '%idx%' and relname not like '%pkey%'"))
            .Should().Be(0, "no partition, kept table or helper is made when the setting is off");
    }

    [Fact]
    public async Task With_the_setting_off_a_start_changes_nothing_in_the_schema()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned: false);
        const string snapshot = "select string_agg(relname || relkind::text, ',' order by relname) from pg_class where relnamespace = 'public'::regnamespace";
        var before = await ScalarAsync<string>(database.ConnectionString, snapshot);

        await WebhookDeliveryPartitioning.AssertReadyAsync(Setting(null), store, Ct);
        await WebhookDeliveryPartitioning.AssertReadyAsync(Setting(false), store, Ct);

        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("r");
        (await ScalarAsync<string>(database.ConnectionString, snapshot)).Should().Be(before);
    }

    [Fact]
    public async Task On_a_fresh_database_the_table_is_range_partitioned_by_day_and_a_row_lands_in_its_day()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned: true);
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        await WebhookDeliveryPartitioning.EnsureCurrentWindowsAsync(store, now, Ct);

        var today = await SeedAsync(store, "pt-a", now);
        var tomorrow = await SeedAsync(store, "pt-a", now.AddDays(1));

        (await KindAsync(database.ConnectionString, DeliveryTable)).Should().Be("p");
        (await ScalarAsync<string>(
            database.ConnectionString,
            "select pg_get_partkeydef(to_regclass('public.mt_doc_webhook_deliveries'))")).Should().Be("RANGE (created_at)");
        (await KindAsync(database.ConnectionString, WebhookDeliveryPartitioning.DefaultPartitionName)).Should().Be("r");
        (await PartitionOfAsync(database.ConnectionString, today)).Should().EndWith("mt_doc_webhook_deliveries_p20261210");
        (await PartitionOfAsync(database.ConnectionString, tomorrow)).Should().EndWith("mt_doc_webhook_deliveries_p20261211");
        (await ScalarAsync<long>(
            database.ConnectionString,
            $"select count(*) from pg_inherits where inhparent = 'public.{DeliveryTable}'::regclass")).Should().Be(
                1 + WebhookDeliveryPartitioning.WindowsBehind + 1 + WebhookDeliveryPartitioning.WindowsAhead,
                "the DEFAULT partition and one for each day from yesterday to a week ahead");
    }

    [Fact]
    public async Task A_row_for_a_day_with_no_partition_lands_in_default_and_is_still_read()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned: true);
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        await WebhookDeliveryPartitioning.EnsureCurrentWindowsAsync(store, now, Ct);

        var old = await SeedAsync(store, "pt-a", now.AddDays(-30));

        (await PartitionOfAsync(database.ConnectionString, old)).Should().EndWith(WebhookDeliveryPartitioning.DefaultPartitionName);
        await using var session = store.QuerySession("pt-a");
        (await session.LoadAsync<WebhookDelivery>(old, Ct)).Should().NotBeNull("a row in DEFAULT is read like any other");
        (await session.Query<WebhookDelivery>().Where(d => d.Id == old).CountAsync(Ct)).Should().Be(1);
    }

    [Fact]
    public async Task A_day_the_default_partition_already_holds_rows_for_is_reported_and_the_rest_are_made()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned: true);
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        await SeedAsync(store, "pt-a", now);

        var report = await WebhookDeliveryPartitioning.EnsureCurrentWindowsAsync(store, now, Ct);

        report.BlockedDays.Should().Equal([DateOnly.FromDateTime(now.UtcDateTime)]);
        (await ScalarAsync<long>(
            database.ConnectionString,
            $"select count(*) from pg_inherits where inhparent = 'public.{DeliveryTable}'::regclass")).Should().BeGreaterThan(
                1, "the other days still got their partition");
    }

    [Fact]
    public async Task Reads_the_delivery_list_and_the_retention_path_give_what_the_unpartitioned_table_gives()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var workflow = Guid.NewGuid();
        var plain = await RunScenarioAsync(partitioned: false, now, workflow);
        var split = await RunScenarioAsync(partitioned: true, now, workflow);

        plain.Listed.Should().HaveCount(4);
        split.Listed.Select(x => x.Age).Should().Equal(plain.Listed.Select(x => x.Age), "same rows, newest first");
        split.Page.Select(x => x.Age).Should().Equal(plain.Page.Select(x => x.Age));
        split.Removed.Should().Be(plain.Removed).And.Be(2);
        split.Remaining.Should().BeEquivalentTo(plain.Remaining).And.BeEquivalentTo([1, 3]);
    }

    private sealed record Scenario(
        List<(int Age, Guid Id)> Listed, List<(int Age, Guid Id)> Page, int Removed, List<int> Remaining);

    private async Task<Scenario> RunScenarioAsync(bool partitioned, DateTimeOffset now, Guid workflow)
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned);
        if (partitioned)
        {
            await WebhookDeliveryPartitioning.EnsureCurrentWindowsAsync(store, now, Ct);
        }

        var ages = new[] { 1, 3, 40, 60 };
        var byId = new Dictionary<Guid, int>();
        foreach (var age in ages)
        {
            byId[await SeedAsync(store, "pt-a", now.AddDays(-age), "https://retention.partition.test/x", workflow)] = age;
        }

        await using (var session = store.QuerySession("pt-a"))
        {
            var all = await session.Query<WebhookDelivery>().Where(d => d.WorkflowId == workflow)
                .OrderByDescending(d => d.CreatedAt).ToListAsync(Ct);
            var page = await session.Query<WebhookDelivery>().Where(d => d.WorkflowId == workflow)
                .OrderByDescending(d => d.CreatedAt).Skip(1).Take(2).ToListAsync(Ct);
            var listed = all.Select(d => (byId[d.Id], d.Id)).ToList();
            var paged = page.Select(d => (byId[d.Id], d.Id)).ToList();
            var removed = await SweepAsync(store, now);
            var left = (await session.Query<WebhookDelivery>().Where(d => d.WorkflowId == workflow).ToListAsync(Ct))
                .Select(d => byId[d.Id]).Order().ToList();
            return new Scenario(listed, paged, removed, left);
        }
    }

    private static async Task<int> SweepAsync(IDocumentStore store, DateTimeOffset now)
    {
        var declaration = new RetentionDeclaration<WebhookDelivery>(
            "partition test deliveries",
            cutoff => d => d.Url == "https://retention.partition.test/x" && d.CreatedAt < cutoff,
            _ => TimeSpan.FromDays(7),
            d => d.Url == "https://retention.partition.test/x");
        var result = await RetentionSweeper.TrySweepAllTenantsAsync(
            store, new ConfigurationBuilder().Build(), 9_100_000_622L, "select unnest(array['pt-a'])", [declaration], now,
            NullLogger.Instance, "Partition test", Ct);
        return result.Removed;
    }

    [Fact]
    public async Task With_the_setting_on_a_start_is_refused_while_the_table_is_still_ordinary()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned: false);

        var refused = async () => await WebhookDeliveryPartitioning.AssertReadyAsync(Setting(true), store, Ct);

        (await refused.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("db-partition webhook-deliveries");
    }

    [Fact]
    public async Task With_the_setting_on_a_start_goes_ahead_against_the_partitioned_table()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned: true);

        var ready = async () => await WebhookDeliveryPartitioning.AssertReadyAsync(Setting(true), store, Ct);

        await ready.Should().NotThrowAsync();
    }

    [Fact]
    public void A_table_name_that_is_not_one_this_code_makes_never_reaches_a_statement()
    {
        var day = new DateOnly(2026, 12, 10);

        var injected = () => WebhookDeliveryPartitioning.CreateWindowSql("mt_doc_webhook_deliveries; drop table x", day);
        var quoted = () => WebhookDeliveryPartitioning.CopyTenantPolicyToPartitionsSql("a\"b");

        var trailingLineFeed = () => WebhookDeliveryPartitioning.CreateWindowSql("mt_doc_webhook_deliveries\n", day);

        injected.Should().Throw<ArgumentException>();
        quoted.Should().Throw<ArgumentException>();
        trailingLineFeed.Should().Throw<ArgumentException>("a pattern that ends in a bare dollar accepts one final line feed");
        WebhookDeliveryPartitioning.WindowName(DeliveryTable, day).Should().Be("mt_doc_webhook_deliveries_p20261210");
    }

    [Fact]
    public async Task A_day_is_skipped_and_reported_when_the_table_stays_locked_and_the_next_pass_makes_it()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned: true);
        var day = new DateOnly(2026, 12, 10);
        await using var holder = new NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync(Ct);
        await using var transaction = await holder.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand($"lock table public.{DeliveryTable} in row exclusive mode", holder, transaction))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        var skipped = await WebhookDeliveryPartitioning.EnsureWindowsAsync(connection, DeliveryTable, day, day, Ct);

        skipped.LockedDays.Should().Equal(day);
        skipped.IsComplete.Should().BeFalse();
        await transaction.RollbackAsync(Ct);
        var made = await WebhookDeliveryPartitioning.EnsureWindowsAsync(connection, DeliveryTable, day, day, Ct);
        made.IsComplete.Should().BeTrue();
        (await KindAsync(database.ConnectionString, WebhookDeliveryPartitioning.WindowName(DeliveryTable, day))).Should().Be("r");
    }

    [Fact]
    public async Task A_start_never_fails_because_a_partition_could_not_be_made()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned: false);
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        var plain = async () => await WebhookDeliveryPartitioning.MaintainAsync(store, now, NullLogger.Instance, Ct);
        var forStart = async () => await WebhookDeliveryPartitioning.MaintainOrWarnAsync(store, now, NullLogger.Instance, Ct);

        await plain.Should().ThrowAsync<PostgresException>("the table is not partitioned, so a partition of it cannot be made");
        await forStart.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_partition_made_from_a_session_in_another_time_zone_still_holds_one_utc_day()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        await using var store = await AppliedStoreAsync(database.ConnectionString, partitioned: true);
        var day = new DateOnly(2026, 12, 10);
        await using (var connection = new NpgsqlConnection(database.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await ExecuteOn(connection, "set time_zone 'Asia/Manila'");
            (await WebhookDeliveryPartitioning.EnsureWindowsAsync(connection, DeliveryTable, day, day.AddDays(1), Ct)).IsComplete.Should().BeTrue();
        }

        var lastOfTheDay = await SeedAsync(store, "pt-a", new DateTimeOffset(2026, 12, 10, 23, 59, 59, TimeSpan.Zero).AddTicks(9999990));
        var firstOfTheNext = await SeedAsync(store, "pt-a", new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero));
        var manilaMorning = await SeedAsync(store, "pt-a", new DateTimeOffset(2026, 12, 10, 0, 30, 0, TimeSpan.Zero));

        (await PartitionOfAsync(database.ConnectionString, lastOfTheDay)).Should().EndWith("_p20261210");
        (await PartitionOfAsync(database.ConnectionString, firstOfTheNext)).Should().EndWith("_p20261211");
        (await PartitionOfAsync(database.ConnectionString, manilaMorning)).Should().EndWith("_p20261210");
    }

    private static async Task ExecuteOn(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public void The_windows_a_move_makes_start_a_day_before_the_oldest_row_and_never_reach_back_past_the_cap()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        var (first, last) = WebhookDeliveryMove.WindowRange(now.AddDays(-5), now, now);
        var (cappedFirst, _) = WebhookDeliveryMove.WindowRange(now.AddDays(-1000), now, now);
        var (emptyFirst, emptyLast) = WebhookDeliveryMove.WindowRange(null, null, now);

        first.Should().Be(new DateOnly(2026, 12, 4));
        last.Should().Be(new DateOnly(2026, 12, 17), "a week ahead");
        cappedFirst.Should().Be(new DateOnly(2026, 12, 10).AddDays(-WebhookDeliveryPartitioning.MaxWindowsBack));
        var (farFirst, farLast) = WebhookDeliveryMove.WindowRange(now.AddDays(-5), now.AddYears(5), now);
        var today = new DateOnly(2026, 12, 10);

        farFirst.Should().BeOnOrBefore(today, "one delivery dated far ahead must not move the floor past today");
        farLast.Should().BeOnOrAfter(today);
        (farLast.DayNumber - farFirst.DayNumber).Should().BeLessThan(WebhookDeliveryPartitioning.MaxWindowsBack + 20);
        emptyFirst.Should().Be(new DateOnly(2026, 12, 9));
        emptyLast.Should().Be(new DateOnly(2026, 12, 17));
    }
}
