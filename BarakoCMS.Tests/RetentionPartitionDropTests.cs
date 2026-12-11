using System.Collections.Concurrent;
using System.Diagnostics;
using barakoCMS.Features.WebhookDeliveries;
using barakoCMS.Infrastructure.Partitioning;
using barakoCMS.Infrastructure.Retention;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static BarakoCMS.Tests.PartitionTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// The retention sweep over the partitioned webhook delivery table: whole day partitions past
/// retention are detached and dropped, and rows are deleted one by one only for what a drop cannot
/// reach. #622.
/// </summary>
/// <remarks>
/// The clock is 2026-12-10 12:00 UTC. With a 7 day window the cutoff is 2026-12-03 12:00, so a day
/// partition is droppable from the 2nd on (8 days back and older), the 3rd ends after the cutoff and
/// stays, and yesterday and later are never dropped. Each test names the rule it holds.
/// </remarks>
[Collection("Integration1")]
public class RetentionPartitionDropTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 10);
    private static readonly PartitionedTable Table = new("public", DeliveryTable, "created_at");
    private static readonly TimeSpan SevenDays = TimeSpan.FromDays(7);
    private const long LockKey = 9_100_000_624L;
    private const string TenantA = "pt-a";
    private const string TenantB = "pt-b";

    private sealed class ListLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue((logLevel, formatter(state, exception)));

        public bool Has(LogLevel level, string text) => Lines.Any(l => l.Level == level && l.Text.Contains(text));
    }

    private sealed class Scratch(MigrationScratchDatabase database, DocumentStore store) : IAsyncDisposable
    {
        public string ConnectionString => database.ConnectionString;

        public DocumentStore Store => store;

        public async ValueTask DisposeAsync()
        {
            await store.DisposeAsync();
            await database.DisposeAsync();
        }
    }

    private async Task<Scratch> NewAsync(bool partitioned = true)
    {
        var database = await MigrationScratchDatabase.CreateAsync(fixture, started: false);
        return new Scratch(database, await AppliedStoreAsync(database.ConnectionString, partitioned));
    }

    private static string Window(int ageDays) => WebhookDeliveryPartitioning.WindowName(DeliveryTable, Today.AddDays(-ageDays));

    /// <summary>Makes the day partitions from <paramref name="oldestAge"/> days back to <paramref name="newestAge"/> days back (negative is ahead).</summary>
    private static async Task MakeWindowsAsync(Scratch scratch, int oldestAge, int newestAge)
    {
        await using var connection = scratch.Store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        var report = await WebhookDeliveryPartitioning.EnsureWindowsAsync(
            connection, DeliveryTable, Today.AddDays(-oldestAge), Today.AddDays(-newestAge), Ct);
        report.IsComplete.Should().BeTrue("the partitions have to exist before a row is written for their day");
    }

    private static Task<Guid> SeedAsync(Scratch scratch, string tenant, DateTimeOffset createdAt) =>
        PartitionTestSupport.SeedAsync(scratch.Store, tenant, createdAt);

    private static PartitionedRetentionDeclaration<WebhookDelivery> Declaration(Func<string, TimeSpan?> windowFor) =>
        new(new RetentionDeclaration<WebhookDelivery>(
                "partition drop test", cutoff => d => d.CreatedAt < cutoff, windowFor),
            Table, new PartitionDropper(Table));

    private static string PartitionsSql(params string[] tenants) =>
        "select unnest(array[" + string.Join(",", tenants.Select(t => $"'{t}'")) + "])";

    private static Task<RetentionSweepResult> SweepAsync(
        IDocumentStore store, RetentionDeclaration declaration, ILogger logger, params string[] tenants) =>
        RetentionSweeper.TrySweepAllTenantsAsync(
            store, new ConfigurationBuilder().Build(), LockKey, PartitionsSql(tenants), [declaration], Now,
            logger, "Partition drop test", Ct);

    private static async Task<List<string>> DayPartitionsAsync(string connectionString)
    {
        var joined = await ScalarAsync<string>(
            connectionString,
            $"select coalesce(string_agg(c.relname, ',' order by c.relname), '') from pg_inherits i join pg_class c on c.oid = i.inhrelid "
            + $"where i.inhparent = 'public.{DeliveryTable}'::regclass and c.relname ~ '_p[0-9]{{8}}$'");
        return [.. joined.Split(',', StringSplitOptions.RemoveEmptyEntries)];
    }

    private static async Task<bool> ExistsAsync(string connectionString, Guid id) =>
        await ScalarAsync<long>(
            connectionString, $"select count(*) from public.{DeliveryTable} where id = @id", ("id", id)) == 1;

    private static async Task<bool> RelationExistsAsync(string connectionString, string name) =>
        await ScalarAsync<long>(connectionString, "select count(*) from pg_class where relname = @name", ("name", name)) == 1;

    [Fact]
    public async Task A_partition_past_retention_is_detached_and_dropped_and_its_rows_go_with_it()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var old = await SeedAsync(scratch, TenantA, Now.AddDays(-10));
        var older = await SeedAsync(scratch, TenantA, Now.AddDays(-9));
        var recent = await SeedAsync(scratch, TenantA, Now.AddDays(-2));
        var before = await DayPartitionsAsync(scratch.ConnectionString);
        before.Should().HaveCount(14).And.Contain(Window(10));
        (await PartitionOfAsync(scratch.ConnectionString, old)).Should().EndWith(Window(10), "the row has to be in the partition for the drop to mean anything");
        var log = new ListLogger();

        var result = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), log, TenantA);

        var after = await DayPartitionsAsync(scratch.ConnectionString);
        after.Should().HaveCount(9, "ages 12 to 8 are past the cutoff and the nine newer days remain").And.NotContain(Window(10));
        after.Should().Contain(Window(7)).And.Contain(Window(2));
        (await ScalarAsync<long>(
            scratch.ConnectionString,
            $"select count(*) from pg_inherits where inhrelid = to_regclass('public.{Window(10)}')")).Should().Be(0, "the partition is no longer a child of the table");
        (await RelationExistsAsync(scratch.ConnectionString, Window(10))).Should().BeFalse("it was dropped, not only detached");
        (await ExistsAsync(scratch.ConnectionString, old)).Should().BeFalse();
        (await ExistsAsync(scratch.ConnectionString, older)).Should().BeFalse();
        (await ExistsAsync(scratch.ConnectionString, recent)).Should().BeTrue("a row inside retention is not touched");
        result.WindowsDropped.Should().Be(5);
        result.Removed.Should().Be(0, "rows that leave with a partition are reported as partitions");
        log.Has(LogLevel.Information, "dropped 5 partition(s)").Should().BeTrue();
        log.Lines.Where(l => l.Level >= LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_inside_retention_survives_and_so_does_the_partition_that_ends_after_the_cutoff()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var straddling = await SeedAsync(scratch, TenantA, Now.AddDays(-7).AddHours(-6));
        var inside = await SeedAsync(scratch, TenantA, Now.AddDays(-3));
        (await PartitionOfAsync(scratch.ConnectionString, straddling)).Should().EndWith(Window(7));

        var result = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), NullLogger.Instance, TenantA);

        result.WindowsDropped.Should().Be(5);
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().Contain(Window(7), "the 3rd ends after the cutoff, so a row in it is kept one window longer");
        (await ExistsAsync(scratch.ConnectionString, straddling)).Should().BeTrue("a row is kept up to one window longer than its window, never shorter");
        (await ExistsAsync(scratch.ConnectionString, inside)).Should().BeTrue();
        result.Removed.Should().Be(0);
    }

    [Fact]
    public async Task A_window_one_tenant_is_still_inside_is_kept_and_a_tenant_with_a_longer_keep_loses_nothing()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 33, newestAge: -1);
        TimeSpan? WindowFor(string tenant) => tenant == TenantB ? TimeSpan.FromDays(30) : SevenDays;
        var a32 = await SeedAsync(scratch, TenantA, Now.AddDays(-32));
        var b32 = await SeedAsync(scratch, TenantB, Now.AddDays(-32));
        var a20 = await SeedAsync(scratch, TenantA, Now.AddDays(-20));
        var b20 = await SeedAsync(scratch, TenantB, Now.AddDays(-20));
        var a12 = await SeedAsync(scratch, TenantA, Now.AddDays(-12));
        var b12 = await SeedAsync(scratch, TenantB, Now.AddDays(-12));
        var a3 = await SeedAsync(scratch, TenantA, Now.AddDays(-3));
        var b3 = await SeedAsync(scratch, TenantB, Now.AddDays(-3));
        var log = new ListLogger();

        var result = await SweepAsync(scratch.Store, Declaration(WindowFor), log, TenantA, TenantB);

        var names = await DayPartitionsAsync(scratch.ConnectionString);
        names.Should().NotBeEmpty();
        names.Should().NotContain(Window(32), "every tenant is past its window there").And.NotContain(Window(31));
        // Empty partitions between the two cutoffs stay: only the longest window decides which are due.
        names.Should().Contain(Window(30), "it ends after the longest cutoff").And.Contain(Window(29)).And.Contain(Window(25))
            .And.Contain(Window(20)).And.Contain(Window(12));
        (await ExistsAsync(scratch.ConnectionString, a32)).Should().BeFalse("it left with its partition");
        (await ExistsAsync(scratch.ConnectionString, b32)).Should().BeFalse();
        (await ExistsAsync(scratch.ConnectionString, b20)).Should().BeTrue("the tenant that keeps 30 days still has 10 days left");
        (await ExistsAsync(scratch.ConnectionString, b12)).Should().BeTrue();
        (await ExistsAsync(scratch.ConnectionString, b3)).Should().BeTrue();
        (await ExistsAsync(scratch.ConnectionString, a20)).Should().BeFalse("the tenant that keeps 7 days is deleted by row inside the partition that stays");
        (await ExistsAsync(scratch.ConnectionString, a12)).Should().BeFalse();
        (await ExistsAsync(scratch.ConnectionString, a3)).Should().BeTrue();
        result.Removed.Should().Be(2);
        result.WindowsDropped.Should().Be(3);
        log.Has(LogLevel.Information, "retention removed 2 row(s)").Should().BeTrue();
    }

    [Fact]
    public async Task A_tenant_outside_the_list_with_a_longer_keep_holds_its_window_and_the_rest_are_deleted_by_row()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 25, newestAge: -1);
        TimeSpan? WindowFor(string tenant) => tenant == TenantB ? TimeSpan.FromDays(30) : SevenDays;
        var a20 = await SeedAsync(scratch, TenantA, Now.AddDays(-20));
        var b20 = await SeedAsync(scratch, TenantB, Now.AddDays(-20));

        var result = await SweepAsync(scratch.Store, Declaration(WindowFor), NullLogger.Instance, TenantA);

        (await DayPartitionsAsync(scratch.ConnectionString)).Should().Contain(Window(20), "the re-read under the drop finds a tenant still inside its window");
        (await ExistsAsync(scratch.ConnectionString, b20)).Should().BeTrue();
        (await ExistsAsync(scratch.ConnectionString, a20)).Should().BeFalse("a kept partition does not keep a listed tenant's expired rows");
        result.Removed.Should().Be(1);
    }

    [Fact]
    public async Task A_tenant_that_keeps_its_rows_forever_stops_every_drop_and_the_others_are_deleted_by_row()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 25, newestAge: -1);
        TimeSpan? WindowFor(string tenant) => tenant == TenantB ? null : SevenDays;
        var a20 = await SeedAsync(scratch, TenantA, Now.AddDays(-20));
        var b20 = await SeedAsync(scratch, TenantB, Now.AddDays(-20));

        var result = await SweepAsync(scratch.Store, Declaration(WindowFor), NullLogger.Instance, TenantA, TenantB);

        result.WindowsDropped.Should().Be(0);
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().HaveCount(27, "no partition is dropped while one tenant keeps rows forever");
        (await ExistsAsync(scratch.ConnectionString, b20)).Should().BeTrue();
        (await ExistsAsync(scratch.ConnectionString, a20)).Should().BeFalse("the tenant with a window is deleted by row, as it always was");
        result.Removed.Should().Be(1);
    }

    [Fact]
    public async Task The_newest_windows_are_never_dropped_whatever_the_window_is()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 3, newestAge: -1);
        var yesterday = await SeedAsync(scratch, TenantA, Now.AddDays(-1));
        var twoDaysBack = await SeedAsync(scratch, TenantA, Now.AddDays(-2));
        var today = await SeedAsync(scratch, TenantA, Now.AddMinutes(-30));

        var result = await SweepAsync(scratch.Store, Declaration(_ => TimeSpan.FromHours(1)), NullLogger.Instance, TenantA);

        var names = await DayPartitionsAsync(scratch.ConnectionString);
        names.Should().NotBeEmpty();
        names.Should().NotContain(Window(3)).And.NotContain(Window(2), "two days back is older than the newest windows");
        names.Should().Contain(Window(1)).And.Contain(Window(0)).And.Contain(Window(-1), "yesterday, today and tomorrow stay");
        result.WindowsDropped.Should().Be(2);
        (await ExistsAsync(scratch.ConnectionString, twoDaysBack)).Should().BeFalse();
        (await ExistsAsync(scratch.ConnectionString, yesterday)).Should().BeFalse("yesterday's partition stays, so its expired row is deleted by row");
        (await ExistsAsync(scratch.ConnectionString, today)).Should().BeTrue("half an hour old is inside a one hour window");
        result.Removed.Should().Be(1);
    }

    [Fact]
    public async Task A_default_partition_under_another_name_is_never_dropped_and_its_expired_rows_are_deleted_by_row()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        await ExecuteAsync(
            scratch.ConnectionString,
            $"alter table public.{WebhookDeliveryPartitioning.DefaultPartitionName} rename to {DeliveryTable}_p20200101");
        var inDefault = await SeedAsync(scratch, TenantA, Now.AddDays(-100));
        (await PartitionOfAsync(scratch.ConnectionString, inDefault)).Should().EndWith("_p20200101", "the old default partition is where a row with no day goes");

        var result = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), NullLogger.Instance, TenantA);

        result.WindowsDropped.Should().Be(5, "the day partitions past the cutoff still go");
        (await RelationExistsAsync(scratch.ConnectionString, DeliveryTable + "_p20200101")).Should().BeTrue("a DEFAULT partition is never dropped");
        (await ExistsAsync(scratch.ConnectionString, inDefault)).Should().BeFalse("a child the drop cannot read leaves the pass partial, so its expired rows are deleted by row");
        result.Removed.Should().Be(1);
    }

    [Fact]
    public async Task A_child_whose_bounds_are_wider_than_its_name_is_never_dropped_and_rows_inside_retention_survive()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 1, newestAge: -1);
        await ExecuteAsync(
            scratch.ConnectionString,
            $"create table public.{DeliveryTable}_p20200101 partition of public.{DeliveryTable} "
            + "for values from ('2020-01-01 00:00:00+00') to ('2026-12-09 00:00:00+00')");
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-20));
        var inside = await SeedAsync(scratch, TenantA, Now.AddDays(-5));
        (await PartitionOfAsync(scratch.ConnectionString, inside)).Should().EndWith("_p20200101");

        var result = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), NullLogger.Instance, TenantA);

        result.WindowsDropped.Should().Be(0, "its name says one old day and its bounds say six years");
        (await RelationExistsAsync(scratch.ConnectionString, DeliveryTable + "_p20200101")).Should().BeTrue();
        (await ExistsAsync(scratch.ConnectionString, inside)).Should().BeTrue("a row inside retention is never lost to a drop");
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse("the child is unknown, so the row delete reaches its expired rows");
        result.Removed.Should().Be(1);
    }

    [Fact]
    public async Task A_child_with_a_name_outside_the_pattern_has_its_expired_rows_deleted_by_row_in_the_same_pass()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: 9);
        await ExecuteAsync(
            scratch.ConnectionString,
            $"create table public.{DeliveryTable}_hand_made partition of public.{DeliveryTable} "
            + "for values from ('2026-12-02 00:00:00+00') to ('2026-12-03 00:00:00+00')");
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-8));
        (await PartitionOfAsync(scratch.ConnectionString, expired)).Should().EndWith("_hand_made");
        var log = new ListLogger();

        var result = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), log, TenantA);

        result.WindowsDropped.Should().Be(4);
        (await RelationExistsAsync(scratch.ConnectionString, DeliveryTable + "_hand_made")).Should().BeTrue();
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse();
        result.Removed.Should().Be(1);
        log.Has(LogLevel.Warning, "not day partitions").Should().BeTrue();
    }

    [Fact]
    public async Task A_child_in_another_schema_is_never_targeted_and_its_expired_rows_are_deleted_by_row()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: 9);
        await ExecuteAsync(scratch.ConnectionString, "create schema other_drop");
        await ExecuteAsync(
            scratch.ConnectionString,
            $"create table other_drop.{Window(8)} partition of public.{DeliveryTable} "
            + "for values from ('2026-12-02 00:00:00+00') to ('2026-12-03 00:00:00+00')");
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-8));
        var log = new ListLogger();
        (await PartitionOfAsync(scratch.ConnectionString, expired)).Should().Contain("other_drop");

        var result = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), log, TenantA);

        result.WindowsDropped.Should().Be(4);
        (await ScalarAsync<long>(
            scratch.ConnectionString,
            $"select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'other_drop' and c.relname = '{Window(8)}'"))
            .Should().Be(1, "the same name in another schema is not ours to drop");
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse();
        result.Removed.Should().Be(1);
        log.Has(LogLevel.Warning, $"other_drop.{Window(8)}").Should().BeTrue("the log names the child it does not touch");
    }

    [Fact]
    public async Task A_partition_kept_for_a_tenant_takes_no_lock_on_the_table()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 20, newestAge: 20);
        await MakeWindowsAsync(scratch, oldestAge: 3, newestAge: -1);
        TimeSpan? WindowFor(string tenant) => tenant == TenantB ? TimeSpan.FromDays(30) : SevenDays;
        var b20 = await SeedAsync(scratch, TenantB, Now.AddDays(-20));
        var log = new ListLogger();
        await using var holder = new NpgsqlConnection(scratch.ConnectionString);
        await holder.OpenAsync(Ct);
        var open = await holder.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand($"lock table public.{DeliveryTable} in row exclusive mode", holder, open))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        try
        {
            await SweepAsync(scratch.Store, Declaration(WindowFor), log, TenantA);
        }
        finally
        {
            await open.RollbackAsync(Ct);
        }

        (await DayPartitionsAsync(scratch.ConnectionString)).Should().Contain(Window(20));
        (await ExistsAsync(scratch.ConnectionString, b20)).Should().BeTrue();
        log.Has(LogLevel.Warning, "could not detach and drop").Should().BeFalse("a kept partition is decided before any lock on the table is asked for");
    }

    [Fact]
    public async Task Rows_past_retention_in_the_default_partition_are_deleted_by_row_and_the_rest_stay()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: 8);
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-40));
        var inside = await SeedAsync(scratch, TenantA, Now.AddDays(-3));
        (await PartitionOfAsync(scratch.ConnectionString, expired)).Should().EndWith(WebhookDeliveryPartitioning.DefaultPartitionName);
        (await PartitionOfAsync(scratch.ConnectionString, inside)).Should().EndWith(WebhookDeliveryPartitioning.DefaultPartitionName);

        var result = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), NullLogger.Instance, TenantA);

        result.WindowsDropped.Should().Be(5);
        result.Removed.Should().Be(1, "a drop cannot reach the DEFAULT partition");
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse();
        (await ExistsAsync(scratch.ConnectionString, inside)).Should().BeTrue();
    }

    [Fact]
    public async Task A_pass_drops_at_most_the_bound_and_deletes_the_rest_by_row_until_the_next_pass_drops_them()
    {
        await using var scratch = await NewAsync();
        var oldest = 8 + PartitionDropper.MaxWindowsPerPass + 3;
        await MakeWindowsAsync(scratch, oldestAge: oldest, newestAge: -1);
        var inDropped = await SeedAsync(scratch, TenantA, Now.AddDays(-(oldest - 1)));
        var inRemaining = await SeedAsync(scratch, TenantA, Now.AddDays(-9));
        var recent = await SeedAsync(scratch, TenantA, Now.AddDays(-2));
        var log = new ListLogger();
        var declaration = Declaration(_ => SevenDays);

        var first = await SweepAsync(scratch.Store, declaration, log, TenantA);

        first.WindowsDropped.Should().Be(PartitionDropper.MaxWindowsPerPass);
        var names = await DayPartitionsAsync(scratch.ConnectionString);
        names.Should().NotBeEmpty();
        names.Should().NotContain(Window(oldest)).And.Contain(Window(11), "the oldest ten are gone and the four newest due ones wait");
        (await ExistsAsync(scratch.ConnectionString, inDropped)).Should().BeFalse();
        (await ExistsAsync(scratch.ConnectionString, inRemaining)).Should().BeFalse("a partial pass does not let an expired row wait for the next drop");
        (await ExistsAsync(scratch.ConnectionString, recent)).Should().BeTrue();
        first.Removed.Should().Be(1);
        log.Has(LogLevel.Information, "4 more partition(s)").Should().BeTrue();

        var second = await SweepAsync(scratch.Store, declaration, log, TenantA);

        second.WindowsDropped.Should().Be(4);
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().NotContain(Window(11)).And.Contain(Window(7));
    }

    [Fact]
    public async Task A_drop_that_cannot_get_its_lock_stops_the_pass_deletes_by_row_and_the_next_pass_drops()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-10));
        var log = new ListLogger();
        await using var holder = new NpgsqlConnection(scratch.ConnectionString);
        await holder.OpenAsync(Ct);
        var open = await holder.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand($"lock table public.{DeliveryTable} in row exclusive mode", holder, open))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        var clock = Stopwatch.StartNew();
        var sweep = SweepAsync(scratch.Store, Declaration(_ => SevenDays), log, TenantA);
        var finished = await Task.WhenAny(sweep, Task.Delay(TimeSpan.FromSeconds(15), Ct));
        clock.Stop();
        try
        {
            finished.Should().BeSameAs(sweep, "the drop gives up at the lock timeout instead of queueing behind the open insert");
            clock.Elapsed.Should().BeLessThan(
                PartitionDropper.DropStatementTimeout / 2, "the lock timeout ends the wait, not the statement timeout");
        }
        finally
        {
            await open.RollbackAsync(Ct);
        }

        var first = await sweep;
        first.WindowsDropped.Should().Be(0);
        first.Removed.Should().Be(1, "the partition stayed, so its expired row is deleted by row");
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse();
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().Contain(Window(10));
        log.Has(LogLevel.Warning, "could not detach and drop a partition").Should().BeTrue();
        log.Lines.Where(l => l.Level >= LogLevel.Error).Should().BeEmpty();

        var second = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), log, TenantA);

        second.WindowsDropped.Should().Be(5, "with the table free the next pass drops what the first left");
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().NotContain(Window(10));
    }

    [Fact]
    public async Task A_pass_that_lost_its_lock_drops_nothing_and_the_row_delete_still_runs()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-10));
        var declaration = Declaration(_ => SevenDays);
        declaration.BindLease(_ => Task.FromResult(false));

        var result = await declaration.DropEligibleAsync(scratch.Store, [TenantA], Now, Ct);
        await using var session = scratch.Store.LightweightSession(TenantA);
        var removed = await declaration.SweepAsync(session, TenantA, Now, Ct);

        result.LeaseLost.Should().BeTrue();
        result.Dropped.Should().BeEmpty();
        result.IsComplete.Should().BeFalse();
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().Contain(Window(10));
        removed.Should().Be(1, "a partial pass never skips the row delete");
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse();
    }

    [Fact]
    public async Task A_pass_on_a_node_that_does_not_hold_the_sweep_lock_drops_nothing()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        await using var other = new NpgsqlConnection(scratch.ConnectionString);
        await other.OpenAsync(Ct);
        await using (var take = new NpgsqlCommand("select pg_advisory_lock(@key)", other))
        {
            take.Parameters.AddWithValue("key", LockKey);
            await take.ExecuteScalarAsync(Ct);
        }

        var skipped = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), NullLogger.Instance, TenantA);

        skipped.LockHeld.Should().BeFalse();
        skipped.WindowsDropped.Should().Be(0);
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().HaveCount(14);

        await using (var release = new NpgsqlCommand("select pg_advisory_unlock(@key)", other))
        {
            release.Parameters.AddWithValue("key", LockKey);
            await release.ExecuteScalarAsync(Ct);
        }

        var ran = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), NullLogger.Instance, TenantA);

        ran.WindowsDropped.Should().Be(5);
    }

    /// <summary>
    /// One drop pass as the sweeper runs it, then the row delete for <see cref="TenantA"/>, the tenant
    /// on the longest window.
    /// </summary>
    private static async Task<(PartitionDropResult Result, int Removed)> PassAsync(
        Scratch scratch, PartitionedRetentionDeclaration<WebhookDelivery> declaration)
    {
        var result = await declaration.DropEligibleAsync(scratch.Store, [TenantA], Now, Ct);
        await using var session = scratch.Store.LightweightSession(TenantA);
        return (result, await declaration.SweepAsync(session, TenantA, Now, Ct));
    }

    [Fact]
    public async Task A_pass_stopped_by_a_lock_timeout_is_not_complete_and_the_longest_window_tenant_is_row_deleted()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-10));
        await using var holder = new NpgsqlConnection(scratch.ConnectionString);
        await holder.OpenAsync(Ct);
        var open = await holder.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand($"lock table public.{DeliveryTable} in row exclusive mode", holder, open))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        (PartitionDropResult Result, int Removed) pass;
        try
        {
            pass = await PassAsync(scratch, Declaration(_ => SevenDays));
        }
        finally
        {
            await open.RollbackAsync(Ct);
        }

        pass.Result.LockTimedOut.Should().BeTrue();
        pass.Result.IsComplete.Should().BeFalse();
        pass.Removed.Should().Be(1);
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse();
    }

    [Fact]
    public async Task A_pass_stopped_by_the_bound_is_not_complete_and_the_longest_window_tenant_is_row_deleted()
    {
        await using var scratch = await NewAsync();
        var oldest = 8 + PartitionDropper.MaxWindowsPerPass + 3;
        await MakeWindowsAsync(scratch, oldestAge: oldest, newestAge: -1);
        var waiting = await SeedAsync(scratch, TenantA, Now.AddDays(-9));

        var pass = await PassAsync(scratch, Declaration(_ => SevenDays));

        pass.Result.Dropped.Should().HaveCount(PartitionDropper.MaxWindowsPerPass);
        pass.Result.Remaining.Should().Be(4);
        pass.Result.IsComplete.Should().BeFalse();
        pass.Removed.Should().Be(1);
        (await ExistsAsync(scratch.ConnectionString, waiting)).Should().BeFalse();
    }

    [Fact]
    public async Task A_pass_stopped_by_a_lost_lease_is_not_complete_and_the_longest_window_tenant_is_row_deleted()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-10));
        var declaration = Declaration(_ => SevenDays);
        var asked = 0;
        declaration.BindLease(_ => Task.FromResult(++asked != 3));

        var pass = await PassAsync(scratch, declaration);

        pass.Result.Dropped.Should().HaveCount(2, "the lease held for two drops and was gone at the third check");
        pass.Result.LeaseLost.Should().BeTrue();
        pass.Result.IsComplete.Should().BeFalse();
        pass.Removed.Should().Be(1);
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse();
    }

    [Fact]
    public async Task A_pass_stopped_by_a_failed_drop_is_not_complete_and_the_longest_window_tenant_is_row_deleted()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        await ExecuteAsync(scratch.ConnectionString, $"create view public.drop_blocker as select id from public.{Window(12)}");
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-10));

        var pass = await PassAsync(scratch, Declaration(_ => SevenDays));

        pass.Result.Failure.Should().NotBeNull();
        pass.Result.Dropped.Should().BeEmpty();
        pass.Result.IsComplete.Should().BeFalse();
        pass.Removed.Should().Be(1);
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse();
    }

    [Fact]
    public async Task A_pass_whose_lease_check_threw_after_a_drop_reports_what_was_dropped_and_row_deletes_the_longest_window_tenant()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-10));
        var declaration = Declaration(_ => SevenDays);
        var asked = 0;
        declaration.BindLease(_ => ++asked == 2
            ? throw new InvalidOperationException("the lease check failed")
            : Task.FromResult(true));

        var pass = await PassAsync(scratch, declaration);

        pass.Result.Dropped.Should().HaveCount(1, "the first drop finished before the second lease check threw");
        pass.Result.Failure.Should().NotBeNull();
        pass.Result.IsComplete.Should().BeFalse();
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().NotContain(Window(12));
        pass.Removed.Should().Be(1);
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse();
    }

    [Fact]
    public async Task A_failure_partway_still_reports_what_was_dropped_and_the_row_delete_runs()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        await ExecuteAsync(scratch.ConnectionString, $"create view public.drop_blocker as select id from public.{Window(11)}");
        var expired = await SeedAsync(scratch, TenantA, Now.AddDays(-10));
        var log = new ListLogger();

        var result = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), log, TenantA);

        result.WindowsDropped.Should().Be(1, "the oldest went before the second one failed on the view that depends on it");
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().NotContain(Window(12)).And.Contain(Window(11));
        log.Has(LogLevel.Information, "dropped 1 partition(s)").Should().BeTrue();
        log.Lines.Count(l => l.Level == LogLevel.Error).Should().Be(1);
        (await ExistsAsync(scratch.ConnectionString, expired)).Should().BeFalse("a failed pass is partial, so the row delete covers the rest");
        result.Removed.Should().Be(1);
    }

    [Fact]
    public async Task Two_sweeps_at_once_drop_each_partition_once_and_log_no_failure()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var first = new ListLogger();
        var second = new ListLogger();

        var results = await Task.WhenAll(
            SweepAsync(scratch.Store, Declaration(_ => SevenDays), first, TenantA),
            SweepAsync(scratch.Store, Declaration(_ => SevenDays), second, TenantA));

        results.Sum(r => r.WindowsDropped).Should().Be(5, "each partition is dropped once between them");
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().HaveCount(9);
        first.Lines.Concat(second.Lines).Where(l => l.Level >= LogLevel.Error).Should().BeEmpty();
    }

    [Fact]
    public async Task A_table_that_is_not_partitioned_is_swept_by_row_as_before()
    {
        await using var scratch = await NewAsync(partitioned: false);
        var old = await SeedAsync(scratch, TenantA, Now.AddDays(-40));
        var recent = await SeedAsync(scratch, TenantA, Now.AddDays(-3));
        (await KindAsync(scratch.ConnectionString, DeliveryTable)).Should().Be("r");

        var result = await SweepAsync(scratch.Store, Declaration(_ => SevenDays), NullLogger.Instance, TenantA);

        result.Removed.Should().Be(1);
        result.WindowsDropped.Should().Be(0);
        (await ExistsAsync(scratch.ConnectionString, old)).Should().BeFalse();
        (await ExistsAsync(scratch.ConnectionString, recent)).Should().BeTrue();
    }

    private WebhookDeliveryRetentionService Service(Scratch scratch, bool partitioning) =>
        new(scratch.Store,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [WebhookDeliveryRetentionService.RetentionDaysKey] = "7",
                [WebhookDeliveryPartitioning.EnabledKey] = partitioning ? "true" : "false",
            }).Build(),
            NullLogger<WebhookDeliveryRetentionService>.Instance);

    [Fact]
    public async Task The_service_drops_partitions_when_partitioning_is_on()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var old = await SeedAsync(scratch, TenantA, Now.AddDays(-10));
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().Contain(Window(10));

        var (removed, _) = await Service(scratch, partitioning: true).SweepAllTenantsAsync(Now, Ct);

        removed.Should().Be(0);
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().NotContain(Window(10));
        (await ExistsAsync(scratch.ConnectionString, old)).Should().BeFalse();
    }

    [Fact]
    public async Task The_service_deletes_by_row_and_keeps_every_partition_when_partitioning_is_off()
    {
        await using var scratch = await NewAsync();
        await MakeWindowsAsync(scratch, oldestAge: 12, newestAge: -1);
        var old = await SeedAsync(scratch, TenantA, Now.AddDays(-10));
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().Contain(Window(10));

        var (removed, _) = await Service(scratch, partitioning: false).SweepAllTenantsAsync(Now, Ct);

        removed.Should().Be(1, "with the setting off the sweep is the row delete it always was");
        (await DayPartitionsAsync(scratch.ConnectionString)).Should().HaveCount(14);
        (await ExistsAsync(scratch.ConnectionString, old)).Should().BeFalse();
    }

    [Fact]
    public async Task With_the_tenant_filter_enforced_a_partition_past_retention_is_dropped_without_reading_it()
    {
        var app = await EnforcedDatabaseHost.BuildAsync(
            fixture.ConnectionString, Ct, modules => modules.Discover = false,
            settings: new Dictionary<string, string?> { [WebhookDeliveryPartitioning.EnabledKey] = "true" });
        try
        {
            var store = app.Services.GetRequiredService<IDocumentStore>();
            await using (var connection = store.Storage.Database.CreateConnection())
            {
                await connection.OpenAsync(Ct);
                (await WebhookDeliveryPartitioning.EnsureWindowsAsync(
                    connection, DeliveryTable, Today.AddDays(-12), Today.AddDays(-8), Ct)).IsComplete.Should().BeTrue();
            }

            await PartitionTestSupport.SeedAsync(store, "pt-rls-a", Now.AddDays(-10));
            var log = new ListLogger();

            var result = await RetentionSweeper.TrySweepAllTenantsAsync(
                store, app.Services.GetRequiredService<IConfiguration>(), LockKey, "select 1",
                [Declaration(_ => SevenDays)], Now, log, "Partition drop test", Ct);

            result.WindowsDropped.Should().Be(5);
            await using var check = store.Storage.Database.CreateConnection();
            await check.OpenAsync(Ct);
            await using var count = new NpgsqlCommand($"select count(*) from pg_class where relname = '{Window(10)}'", check);
            Convert.ToInt64(await count.ExecuteScalarAsync(Ct)).Should().Be(0);
            log.Lines.Where(l => l.Level >= LogLevel.Error).Should().BeEmpty();
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
