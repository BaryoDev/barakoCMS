using System.Text.Json;
using barakoCMS.Extensions;
using barakoCMS.Features.Public;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using Lists = BarakoCMS.Tests.PublicListColumnsTests;

namespace BarakoCMS.Tests;

/// <summary>
/// The stored totals of plain public lists equal a count of the entries after every kind of write, on
/// an upgraded database and a new one, and a total is counted as before when they cannot be trusted.
/// </summary>
[Collection("Integration2")]
public class PublicListTotalsTests
{
    private const string Stored = "barako_list_counts";
    private const string Type = "post";
    private const string Other = "acme";
    private const string Home = StorageConstants.DefaultTenantId;

    /// <summary>One line for each tenant, type and sensitivity, counted from the entries.</summary>
    private const string Counted =
        "select coalesce(string_agg(line, ',' order by line), '') from ("
        + "select concat_ws('|', tenant_id, list_type, list_sensitivity, count(*)) as line from public.mt_doc_contents "
        + "where list_status = 1 and list_sensitivity in (0, 3) and list_type is not null "
        + "group by tenant_id, list_type, list_sensitivity) c";

    /// <summary>The same lines from the stored rows.</summary>
    private const string Kept =
        "select coalesce(string_agg(line, ',' order by line), '') from ("
        + "select concat_ws('|', tenant_id, list_type, list_sensitivity, sum(n)) as line from public.barako_list_counts "
        + "group by tenant_id, list_type, list_sensitivity having sum(n) <> 0) k";

    /// <summary>Everything the table, its functions and its triggers are made of.</summary>
    private const string Shape = """
        select concat_ws(E'\n',
            (select string_agg(pg_get_functiondef(oid) || pg_get_userbyid(proowner) || coalesce(proacl::text, ''),
                    E'\n' order by proname)
             from pg_proc where proname like 'barako\_list\_counts%'),
            (select string_agg(pg_get_triggerdef(oid) || ' ' || tgenabled::text, E'\n' order by tgname)
             from pg_trigger where tgrelid = to_regclass('public.barako_list_counts') and not tgisinternal),
            (select string_agg(pg_get_triggerdef(oid) || ' ' || tgenabled::text, E'\n' order by tgname)
             from pg_trigger where tgrelid = 'public.mt_doc_contents'::regclass and tgname like 'barako\_list\_counts%'),
            (select string_agg(concat_ws(' ', attname, format_type(atttypid, atttypmod), attnotnull), ',' order by attnum)
             from pg_attribute where attrelid = to_regclass('public.barako_list_counts') and attnum > 0 and not attisdropped),
            (select string_agg(pg_get_constraintdef(oid), ',' order by conname)
             from pg_constraint where conrelid = to_regclass('public.barako_list_counts')),
            (select concat_ws(' ', pg_get_userbyid(relowner), reloptions::text, relrowsecurity, relforcerowsecurity,
                    relacl::text) from pg_class where oid = to_regclass('public.barako_list_counts')),
            (select string_agg(concat_ws(' ', polname, polcmd, pg_get_expr(polqual, polrelid),
                    pg_get_expr(polwithcheck, polrelid)), ',')
             from pg_policy where polrelid = to_regclass('public.barako_list_counts')))
        """;

    private const string Forced =
        "select string_agg(relname || ' ' || relforcerowsecurity, ',' order by relname) from pg_class "
        + "where oid in ('public.mt_doc_contents'::regclass, 'public.barako_list_counts'::regclass)";

    private const string ContentTriggers =
        "select count(*)::text from pg_trigger where tgrelid = 'public.mt_doc_contents'::regclass "
        + "and tgname like 'barako\\_list\\_counts%'";

    /// <summary>The tenants that have a stored row.</summary>
    private const string Partitions =
        "select coalesce(string_agg(t, ',' order by t collate \"C\"), '') "
        + "from (select distinct tenant_id as t from public.barako_list_counts) s";

    private readonly IntegrationTestFixture _factory;

    public PublicListTotalsTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTime Day => new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_way_of_writing_entries_keeps_the_totals_equal_to_a_count(bool walled)
    {
        await using var host = await HostAsync(walled);
        var admin = AdminOf(host);
        var draft = await SeedWritesAsync(host.Store);
        await SameAsync(admin, "create");

        await SessionWritesAsync(host.Store, admin, draft);
        // PostgreSQL refuses COPY into a table whose row security binds the writer.
        if (!walled)
        {
            await BulkWritesAsync(host.Store, admin);
        }

        await SqlWritesAsync(host.Store, admin);
        await UndoneWritesAsync(host.Store, admin);

        await Lists.RawAsync(host.Store, Home, "truncate public.mt_doc_contents");
        (await SameAsync(admin, "truncate")).Should().BeEmpty();
        await Lists.SaveAsync(host.Store, Other, Entry(Type));
        (await SameAsync(admin, "after truncate")).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_tenants_never_see_each_others_totals(bool walled)
    {
        await using var host = await HostAsync(walled);
        await Lists.SaveAsync(host.Store, Home, Entry(Type), Entry(Type));
        await Lists.SaveAsync(host.Store, Other, Entry(Type), Entry(Type), Entry(Type));

        (await TotalAsync(host.Store, Home)).Should().Be(2);
        (await TotalAsync(host.Store, Other)).Should().Be(3);
        var seen = await AsTenantAsync(host.Store, Other,
            "select string_agg(t, ',' order by t collate \"C\") "
            + "from (select distinct tenant_id as t from public.barako_list_counts) s");
        seen.Should().Be(walled ? Other : $"{Home},{Other}", "with the wall on the table itself shows one tenant");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_whole_answer_is_the_same_with_and_without_the_totals(bool walled)
    {
        await using var host = await HostAsync(walled);
        await Lists.SeedMixedAsync(host.Store, Home);
        await Lists.SeedMixedAsync(host.Store, Other);
        var asks = Lists.Asks(host.App);

        var stored = await Lists.AnswersAsync(host, asks);
        var sentStored = Naming(host, Stored);
        await Lists.RawAsync(host.Store, Home,
            "alter table public.mt_doc_contents disable trigger barako_list_counts_upd");
        await ListTotals.CheckAsync(host.Store, Ct);
        var counted = await Lists.AnswersAsync(host, asks);

        sentStored.Should().BeGreaterThan(20, "the first pass has to have read the stored totals");
        Naming(host, Stored).Should().Be(sentStored);
        for (var i = 0; i < asks.Count; i++)
        {
            var what = $"{asks[i].Url} tenant {asks[i].Tenant} member {asks[i].Viewer is not null}";
            stored[i].Head.Should().Be(counted[i].Head, what);
            stored[i].Body.Should().Equal(counted[i].Body, what);
        }

        // Anonymous, a member, a type with no entries and a page past the end.
        Lists.Total(stored[0]).Should().Be(13);
        Lists.Total(stored[asks.FindIndex(a => a.Viewer is not null)]).Should().Be(14);
        Lists.Total(stored[asks.FindIndex(a => a.Url == "/api/public/empty")]).Should().Be(0);
        Lists.Total(stored[asks.FindIndex(a => a.Url.EndsWith("page=21474837", StringComparison.Ordinal))])
            .Should().Be(13);
    }

    /// <summary>
    /// A data-only restore writes the counts and then the entries, whose triggers count them. Only the
    /// triggers and the rebuild write counts, so it adds up in either order.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Counts_written_past_the_triggers_are_left_out(bool walled)
    {
        await using var host = await HostAsync(walled);
        var admin = AdminOf(host);
        var load = $"insert into public.barako_list_counts values ('{Home}', '{Type}', 0, 0, 2)";

        await Lists.RawAsync(host.Store, Home, load);
        await Lists.SaveAsync(host.Store, Home, Entry(Type), Entry(Type));
        (await TotalAsync(host.Store, Home)).Should().Be(2);

        await Lists.RawAsync(host.Store, Home,
            load + " on conflict (tenant_id, list_type, list_sensitivity, slot) do update set n = 9");
        await Lists.RawAsync(host.Store, Home, "update public.barako_list_counts set n = n + 5");

        (await TotalAsync(host.Store, Home)).Should().Be(2);
        (await SameAsync(admin, "direct writes")).Should().NotBeEmpty();
    }

    /// <summary>With one row for each type the two would wait for each other and one would be ended.</summary>
    [Fact]
    public async Task Two_transactions_publishing_two_types_in_opposite_orders_both_commit()
    {
        await using var host = await HostAsync(walled: false);
        var posts = new[] { Entry(Type, ContentStatus.Draft), Entry(Type, ContentStatus.Draft) };
        var pages = new[] { Entry("page", ContentStatus.Draft), Entry("page", ContentStatus.Draft) };
        await Lists.SaveAsync(host.Store, Home, [.. posts, .. pages]);
        await using var one = await OpenAsync(host.Store);
        await using var two = await OpenAsync(host.Store);
        await using var first = await one.BeginTransactionAsync(Ct);
        await using var second = await two.BeginTransactionAsync(Ct);

        await RunAsync(one, Publish(posts[0].Id));
        await RunAsync(two, Publish(pages[0].Id));
        var left = CommitAfterAsync(one, first, Publish(pages[1].Id));
        var right = CommitAfterAsync(two, second, Publish(posts[1].Id));
        await Task.WhenAll(left, right);

        (await SameAsync(AdminOf(host), "both committed")).Should().NotBeEmpty();
        (await TotalAsync(host.Store, Home)).Should().Be(2);
    }

    /// <summary>
    /// A repeatable read writer whose snapshot is older than a change to every shared row, and a
    /// writer that finds every shared row taken. Each gets a row of its own.
    /// </summary>
    [Fact]
    public async Task A_writer_that_cannot_use_a_shared_row_gets_one_of_its_own()
    {
        await using var host = await HostAsync(walled: false);
        var drafts = new[] { Entry(Type, ContentStatus.Draft), Entry(Type, ContentStatus.Draft) };
        await Lists.SaveAsync(host.Store, Home, drafts);
        await Lists.RawAsync(host.Store, Home, PastTheGuard(
            $"insert into public.barako_list_counts select '{Home}', '{Type}', 0, i, 0 from generate_series(0, 15) i"));
        var admin = AdminOf(host);
        (await ScalarAsync(admin, "select count(*)::text from public.barako_list_counts")).Should().Be("16");

        await using (var repeatable = await OpenAsync(host.Store))
        {
            await using var transaction = await repeatable.BeginTransactionAsync(
                System.Data.IsolationLevel.RepeatableRead, Ct);
            await RunAsync(repeatable, "select 1");
            await Lists.RawAsync(host.Store, Home, PastTheGuard("update public.barako_list_counts set n = n"));
            await RunAsync(repeatable, Publish(drafts[0].Id));
            await transaction.CommitAsync(Ct);
        }

        await using (var holder = await OpenAsync(host.Store))
        {
            await RunAsync(holder, "select pg_advisory_lock(1112689475, i) from generate_series(0, 255) i");
            await Lists.RawAsync(host.Store, Home, Publish(drafts[1].Id));
            await RunAsync(holder, "select pg_advisory_unlock_all()");
        }

        (await SameAsync(admin, "rows of their own")).Should().NotBeEmpty();
        (await ScalarAsync(admin, "select (count(*) > 0)::text from public.barako_list_counts where slot < 0"))
            .Should().Be("true");
    }

    /// <summary>
    /// TRUNCATE takes the content table and then, in its trigger, the totals. A list statement that
    /// named the totals first would hold them while it waits for the content table, and one of the two
    /// would be ended as a deadlock. The lock below is the first half of a TRUNCATE.
    /// </summary>
    [Fact]
    public async Task A_list_read_never_deadlocks_with_a_truncate()
    {
        await using var host = await HostAsync(walled: false);
        await Lists.SeedTypeAsync(host.Store, Home);
        await Lists.SaveAsync(host.Store, Home, Entry(Type));
        await Lists.SentByAsync(host, $"/api/public/{Type}?pageSize=5");
        // Sent without Marten, which would run a deadlocked read again and hide it.
        var sent = host.Log.RawCommands.Last(c => c.Sql.Contains(Stored, StringComparison.Ordinal));
        await using var writer = await OpenAsync(host.Store);
        await using var reader = await OpenAsync(host.Store);
        await using var transaction = await writer.BeginTransactionAsync(Ct);
        await RunAsync(writer, "lock table public.mt_doc_contents in access exclusive mode");

        await using var read = new NpgsqlCommand(sent.Sql, reader);
        read.Parameters.AddRange(sent.Parameters.Select(p => p.Clone()).ToArray());
        var reading = read.ExecuteNonQueryAsync(Ct);
        await WaitForBlockedAsync(AdminOf(host), reader.ProcessID);
        await RunAsync(writer, "truncate public.mt_doc_contents");
        await transaction.CommitAsync(Ct);

        await reading;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_total_is_not_counted_from_the_entries(bool walled)
    {
        await using var host = await HostAsync(walled);
        await Lists.SeedTypeAsync(host.Store, Home);
        await Lists.SaveAsync(host.Store, Home, Enumerable.Range(0, 50).Select(_ => Entry(Type)).ToArray());
        await Lists.SentByAsync(host, $"/api/public/{Type}?pageSize=5");
        var stored = host.Log.RawCommands.Last(c => c.Sql.Contains(Stored, StringComparison.Ordinal));

        (await AggregatedAsync(host.Store, stored.Sql, stored.Parameters)).Should().Equal(Stored);

        await Lists.RawAsync(host.Store, Home,
            "alter table public.mt_doc_contents disable trigger barako_list_counts_upd");
        await ListTotals.CheckAsync(host.Store, Ct);
        await Lists.SentByAsync(host, $"/api/public/{Type}?pageSize=5");
        var counted = host.Log.RawCommands.Last(c => c.Sql.Contains("total_rows", StringComparison.Ordinal));
        (await AggregatedAsync(host.Store, counted.Sql, counted.Parameters))
            .Should().Equal(["mt_doc_contents"], "a measure that cannot see the count proves nothing");
    }

    [Fact]
    public async Task A_disabled_trigger_falls_back_to_the_counted_total()
    {
        await using var host = await HostAsync(walled: false);
        await Lists.SeedTypeAsync(host.Store, Home);
        await Lists.SaveAsync(host.Store, Home, Entry(Type), Entry(Type));

        await Lists.RawAsync(host.Store, Home,
            "alter table public.mt_doc_contents disable trigger barako_list_counts_ins");
        await ListTotals.CheckAsync(host.Store, Ct);
        await Lists.SaveAsync(host.Store, Home, Entry(Type));

        ListTotals.IsReady(host.Store).Should().BeFalse();
        var before = Naming(host, Stored);
        (await TotalAsync(host.Store, Home)).Should().Be(3);
        Naming(host, Stored).Should().Be(before);
    }

    [Theory]
    [InlineData("drop trigger barako_list_counts_trunc on public.mt_doc_contents")]
    [InlineData("alter table public.mt_doc_contents disable trigger barako_list_counts_del")]
    [InlineData("drop table public.barako_list_counts")]
    [InlineData("alter table public.barako_list_counts disable trigger barako_list_counts_guard")]
    [InlineData("revoke select on public.barako_list_counts from current_user")]
    [InlineData("revoke insert on public.barako_list_counts from current_user")]
    [InlineData("revoke update on public.barako_list_counts from current_user")]
    [InlineData("revoke delete on public.barako_list_counts from current_user")]
    [InlineData("revoke truncate on public.barako_list_counts from current_user")]
    [InlineData("revoke execute on function public.barako_list_counts_slot() from public, current_user")]
    public async Task The_start_check_refuses_totals_it_cannot_use(string broken)
    {
        await using var host = await HostAsync(walled: false);
        await Lists.SeedTypeAsync(host.Store, Home);
        await Lists.SaveAsync(host.Store, Home, Entry(Type), Entry(Type));

        await Lists.RawAsync(host.Store, Home, broken);
        await ListTotals.CheckAsync(host.Store, Ct);

        ListTotals.IsReady(host.Store).Should().BeFalse();
        (await TotalAsync(host.Store, Home)).Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rebuild_counts_again_after_writes_with_a_trigger_off(bool walled)
    {
        await using var host = await HostAsync(walled);
        var admin = AdminOf(host);
        await Lists.SaveAsync(host.Store, Home, Entry(Type));
        await Lists.RawAsync(host.Store, Home,
            "alter table public.mt_doc_contents disable trigger barako_list_counts_ins");
        await Lists.SaveAsync(host.Store, Home, Entry(Type), Entry("page"));
        await Lists.SaveAsync(host.Store, Other, Entry(Type));
        await Lists.RawAsync(host.Store, Home,
            "alter table public.mt_doc_contents enable trigger barako_list_counts_ins");
        var forced = await ScalarAsync(admin, Forced);
        (await ScalarAsync(admin, Kept)).Should().NotBe(await ScalarAsync(admin, Counted));

        await Lists.RawAsync(host.Store, Home, "select public.barako_list_counts_rebuild()");

        (await SameAsync(admin, "rebuild")).Should().NotBeEmpty();
        (await ScalarAsync(admin, Forced)).Should().Be(forced);
    }

    [Fact]
    public async Task A_rebuild_that_cannot_see_every_row_stops_and_changes_nothing()
    {
        await using var host = await HostAsync(walled: true);
        var admin = AdminOf(host);
        await Lists.SaveAsync(host.Store, Home, Entry(Type), Entry(Type));
        await Lists.SaveAsync(host.Store, Other, Entry(Type));
        var kept = await ScalarAsync(admin, Kept);
        var role = $"barako_reader_{Guid.NewGuid():N}"[..28];
        await ExecuteAsync(admin,
            "alter table public.mt_doc_contents no force row level security;"
            + "alter table public.barako_list_counts no force row level security;"
            + $"create role {role} login password '{role}' nosuperuser;"
            + $"grant usage on schema public to {role};"
            + $"grant select, insert, update, delete on public.mt_doc_contents, public.barako_list_counts to {role}");
        var reader = new NpgsqlConnectionStringBuilder(admin) { Username = role, Password = role }.ConnectionString;

        var rebuild = () => ExecuteAsync(reader,
            $"select set_config('app.tenant_id', '{Home}', false); select public.barako_list_counts_rebuild()");

        (await rebuild.Should().ThrowAsync<PostgresException>())
            .Which.MessageText.Should().Contain("cannot see every tenant");
        (await ScalarAsync(admin, Kept)).Should().Be(kept);
        var repeatable = () => ExecuteAsync(admin,
            "begin isolation level repeatable read; select public.barako_list_counts_rebuild(); commit");
        (await repeatable.Should().ThrowAsync<PostgresException>())
            .Which.MessageText.Should().Contain("read committed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_migration_leaves_what_a_new_database_has(bool walled)
    {
        await using var host = await HostAsync(walled);
        var admin = AdminOf(host);
        await Lists.SaveAsync(host.Store, Home, Entry(Type), Entry(Type));
        await Lists.SaveAsync(host.Store, Other, Entry(Type));
        var fresh = await ScalarAsync(admin, Shape);
        fresh.Should().Contain("CREATE TRIGGER barako_list_counts_ins")
            .And.Contain("CREATE TRIGGER barako_list_counts_guard").And.Contain("barako_list_counts_rebuild");

        await RunFileAsync(host.Store, "rollback-content-list-counts.sql");
        (await ScalarAsync(admin, Shape)).Should().BeEmpty("the rollback removes all of it");
        await RunFileAsync(host.Store, "content-list-counts.sql");

        (await ScalarAsync(admin, Shape)).Should().Be(fresh);
        (await SameAsync(admin, "the migration counts every tenant")).Should().NotBeEmpty();
        await ListTotals.CheckAsync(host.Store, Ct);
        ListTotals.IsReady(host.Store).Should().BeTrue();
    }

    /// <summary>The roles that own the totals table and its functions, and how many objects those are.</summary>
    private const string Owners =
        "select concat_ws('|', count(*), string_agg(distinct pg_get_userbyid(owner)::text, ',')) from ("
        + "select relowner as owner from pg_class where oid = 'public.barako_list_counts'::regclass "
        + "union all select proowner from pg_proc where proname like 'barako\\_list\\_counts%') o";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_file_run_on_the_admin_connection_leaves_the_content_owner_owning_it_all(bool walled)
    {
        await using var host = await HostAsync(walled);
        var admin = AdminOf(host);
        var owner = await ScalarAsync(admin,
            "select pg_get_userbyid(relowner)::text from pg_class where oid = 'public.mt_doc_contents'::regclass");
        await RunFileAsync(host.Store, "rollback-content-list-counts.sql");

        await using (var superuser = new NpgsqlConnection(admin))
        {
            await superuser.OpenAsync(Ct);
            await RunFileAsync(superuser, "content-list-counts.sql");
        }

        (await ScalarAsync(admin, Owners)).Should().Be($"8|{owner}");
        await RunFileAsync(host.Store, "content-list-counts.sql");
    }

    /// <summary>A database whose wall was switched after its table was made.</summary>
    [Theory]
    [InlineData(true, "drop policy marten_tenant_isolation on public.barako_list_counts;"
        + "alter table public.barako_list_counts no force row level security;"
        + "alter table public.barako_list_counts disable row level security")]
    [InlineData(false, "alter table public.barako_list_counts enable row level security;"
        + "alter table public.barako_list_counts force row level security;"
        + "create policy marten_tenant_isolation on public.barako_list_counts using (false)")]
    [InlineData(false, "alter table public.barako_list_counts enable row level security;"
        + "alter table public.barako_list_counts force row level security")]
    public async Task Db_migrate_gives_the_totals_the_tenant_policy_the_wall_setting_asks_for(
        bool walled, string switched)
    {
        await using var host = await HostAsync(walled);
        var admin = AdminOf(host);
        var right = await ScalarAsync(admin, Shape);
        await Lists.RawAsync(host.Store, Home, switched);
        (await ScalarAsync(admin, Shape)).Should().NotBe(right);

        (await host.App.RunBarakoCommandsAsync(["db-migrate"])).Should().Be(0);

        (await ScalarAsync(admin, Shape)).Should().Be(right);
    }

    [Theory]
    [InlineData("rollback-content-list-counts.sql")]
    [InlineData("rollback-content-list-columns.sql")]
    public async Task After_a_rollback_the_app_still_answers_and_writes(string file)
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using (var first = await SlugLookupIndexTests.StartAsync(database.ConnectionString))
        {
            await Lists.SaveAsync(first.Services.GetRequiredService<IDocumentStore>(), Home, Entry(Type));
        }

        await database.ExecuteAsync(await File.ReadAllTextAsync(PathOf(file), Ct));
        (await ScalarAsync(database.ConnectionString, ContentTriggers)).Should().Be("0");

        await using var after = await SlugLookupIndexTests.StartAsync(database.ConnectionString);
        var store = after.Services.GetRequiredService<IDocumentStore>();
        ListTotals.IsReady(store).Should().BeFalse();
        await Lists.SaveAsync(store, Home, Entry(Type));
        await SaveChangeDeleteAsync(store);
        await using var session = store.QuerySession();
        (await session.Query<Content>().CountAsync(c => c.ContentType == Type, Ct)).Should().Be(2);
        // Without the columns the list is the plain query, which PublicListColumnsTests covers.
        if (ListColumns.IsReady(store))
        {
            (await TotalAsync(store, Home)).Should().Be(2);
        }
    }

    /// <summary>The default tenant cannot be erased, so the cleanup is called for it here. It holds two partitions.</summary>
    [Fact]
    public async Task The_erase_cleanup_removes_only_the_totals_of_a_tenant_with_no_entries_left()
    {
        await using var host = await HostAsync(walled: false);
        var admin = AdminOf(host);
        await Lists.SaveAsync(host.Store, Home, Entry(Type));
        await Lists.SaveAsync(host.Store, Tenant.DefaultSlug, Entry(Type));
        await Lists.SaveAsync(host.Store, Other, Entry(Type));
        var cleanup = new ListCountsEraseCleanup(host.Store);

        await cleanup.CleanUpAsync(Other, 100, Ct);
        (await ScalarAsync(admin, Partitions)).Should().Be($"{Home},{Other},default", "the tenant has an entry");

        await Lists.RawAsync(host.Store, Home, $"delete from public.mt_doc_contents where tenant_id = '{Other}'");
        await cleanup.CleanUpAsync(Other, 100, Ct);
        (await ScalarAsync(admin, Partitions)).Should().Be($"{Home},default", "only the erased tenant's rows go");

        await Lists.RawAsync(host.Store, Home, "delete from public.mt_doc_contents");
        await cleanup.CleanUpAsync(Tenant.DefaultSlug, 100, Ct);
        (await ScalarAsync(admin, Partitions)).Should().BeEmpty("the default tenant is two partitions");
    }

    /// <summary>One part of the tenant policy wrong at a time, with the wall on and off.</summary>
    [Theory]
    [InlineData(true, "drop policy marten_tenant_isolation on public.barako_list_counts")]
    [InlineData(true, "alter table public.barako_list_counts disable row level security")]
    [InlineData(true, "alter table public.barako_list_counts no force row level security")]
    [InlineData(false, "create policy marten_tenant_isolation on public.barako_list_counts using (false)")]
    [InlineData(false, "alter table public.barako_list_counts enable row level security")]
    [InlineData(false, "alter table public.barako_list_counts force row level security")]
    public async Task A_start_puts_back_each_part_of_the_totals_policy(bool walled, string switched)
    {
        await using var host = await HostAsync(walled);
        var admin = AdminOf(host);
        var right = await ScalarAsync(admin, Shape);
        await Lists.RawAsync(host.Store, Home, switched);
        (await ScalarAsync(admin, Shape)).Should().NotBe(right);

        await host.App.ApplyMartenSchemaAsync();

        (await ScalarAsync(admin, Shape)).Should().Be(right);
    }

    [Fact]
    public async Task The_drop_statements_remove_every_totals_object_and_entries_still_save()
    {
        await using var host = await HostAsync(walled: true);
        var admin = AdminOf(host);
        await Lists.SaveAsync(host.Store, Home, Entry(Type), Entry(Type));

        await Lists.RawAsync(host.Store, Home, ListTotals.DropSql("public"));
        await Lists.RawAsync(host.Store, Home, ListTotals.DropSql("public"));

        (await ScalarAsync(admin, Shape)).Should().BeEmpty();
        await ListTotals.CheckAsync(host.Store, Ct);
        ListTotals.IsReady(host.Store).Should().BeFalse();
        await SaveChangeDeleteAsync(host.Store);
        (await TotalAsync(host.Store, Home)).Should().Be(2);
    }

    /// <summary>With the wall off the rebuild's own lock on the entries is what stops a writer.</summary>
    [Fact]
    public async Task A_rebuild_holds_off_writers_and_then_leaves_direct_writes_out()
    {
        await using var host = await HostAsync(walled: false);
        var draft = Entry(Type, ContentStatus.Draft);
        await Lists.SaveAsync(host.Store, Home, draft, Entry(Type));
        await using var rebuilder = await OpenAsync(host.Store);
        await using var transaction = await rebuilder.BeginTransactionAsync(Ct);
        await RunAsync(rebuilder, "select public.barako_list_counts_rebuild()");

        await WriteRefusedAsync(host.Store, draft.Id);
        await using var direct = new NpgsqlCommand(
            $"insert into public.barako_list_counts values ('{Home}', '{Type}', 0, 999, 5)", rebuilder);
        (await direct.ExecuteNonQueryAsync(Ct)).Should().Be(0, "the rebuild is over, though its transaction is not");

        await transaction.CommitAsync(Ct);
        (await SameAsync(AdminOf(host), "rebuild")).Should().NotBeEmpty();
    }

    /// <summary>
    /// The file up to the first thing it creates. Its triggers stop writers too, but only from where
    /// they are made.
    /// </summary>
    [Fact]
    public async Task The_migration_holds_off_writers_before_it_creates_anything()
    {
        await using var host = await HostAsync(walled: false);
        var draft = Entry(Type, ContentStatus.Draft);
        await Lists.SaveAsync(host.Store, Home, draft);
        var file = await File.ReadAllTextAsync(PathOf("content-list-counts.sql"), Ct);
        await using var migrator = await OpenAsync(host.Store);
        await using var transaction = await migrator.BeginTransactionAsync(Ct);

        await RunAsync(migrator, file[..file.IndexOf("CREATE TABLE IF NOT EXISTS", StringComparison.Ordinal)]);

        await WriteRefusedAsync(host.Store, draft.Id);
    }

    /// <summary>
    /// A second run waits for a reader of the entries. Holding the totals while it waits would deadlock
    /// with a list read, which takes the entries and then the totals.
    /// </summary>
    [Fact]
    public async Task A_second_run_of_the_migration_takes_the_entries_before_the_totals()
    {
        await using var host = await HostAsync(walled: false);
        var admin = AdminOf(host);
        await using var reader = await OpenAsync(host.Store);
        await using var migrator = await OpenAsync(host.Store);
        await using var reading = await reader.BeginTransactionAsync(Ct);
        await RunAsync(reader, "lock table public.mt_doc_contents in access share mode");

        var migrating = RunFileAsync(migrator, "content-list-counts.sql");
        await WaitForBlockedAsync(admin, migrator.ProcessID);
        var held = await ScalarAsync(admin,
            "select coalesce(string_agg(mode, ','), '') from pg_locks "
            + $"where pid = {migrator.ProcessID} and granted and relation = 'public.barako_list_counts'::regclass");
        await reading.CommitAsync(Ct);
        await migrating;

        held.Should().BeEmpty();
    }

    /// <summary>
    /// With every shared row taken, or in a repeatable read transaction, a writer does not wait and
    /// takes the row named after its own backend.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_writer_with_no_shared_row_to_take_writes_one_named_after_itself(bool repeatableRead)
    {
        await using var host = await HostAsync(walled: false);
        var draft = Entry(Type, ContentStatus.Draft);
        await Lists.SaveAsync(host.Store, Home, draft);
        await using var holder = await OpenAsync(host.Store);
        if (!repeatableRead)
        {
            await RunAsync(holder, "select pg_advisory_lock(1112689475, i) from generate_series(0, 255) i");
        }

        await using var writer = await OpenAsync(host.Store);
        await RunAsync(writer, "set lock_timeout = '1s'");
        await using var transaction = await writer.BeginTransactionAsync(
            repeatableRead ? System.Data.IsolationLevel.RepeatableRead : System.Data.IsolationLevel.ReadCommitted, Ct);
        await RunAsync(writer, Publish(draft.Id));
        await transaction.CommitAsync(Ct);
        await RunAsync(holder, "select pg_advisory_unlock_all()");

        (await ScalarAsync(AdminOf(host),
                "select coalesce(string_agg(concat_ws(' ', slot, n), ','), '') from public.barako_list_counts"))
            .Should().Be($"-{writer.ProcessID} 1");
    }

    private async Task<Lists.Host> HostAsync(bool walled)
    {
        var host = await Lists.HostAsync(_factory, walled);
        ListTotals.IsReady(host.Store).Should().BeTrue();
        return host;
    }

    /// <summary>The fixture's superuser on the host's database, which row level security never binds.</summary>
    private string AdminOf(Lists.Host host) => new NpgsqlConnectionStringBuilder(_factory.ConnectionString)
    {
        Database = new NpgsqlConnectionStringBuilder(
            host.App.Configuration.GetConnectionString("DefaultConnection")).Database,
    }.ConnectionString;

    private static Content Entry(
        string type, ContentStatus status = ContentStatus.Published,
        SensitivityLevel sensitivity = SensitivityLevel.Public) => Lists.Entry(type, Day, status, sensitivity);

    /// <summary>Entries of each kind a total counts or leaves out, and the draft the writes below change.</summary>
    private static async Task<Guid> SeedWritesAsync(IDocumentStore store)
    {
        var draft = Entry(Type, ContentStatus.Draft);
        await Lists.SaveAsync(store, Home, draft, Entry(Type), Entry("page"), Entry(Type, ContentStatus.Archived),
            Entry(Type, sensitivity: SensitivityLevel.Members), Entry(Type, sensitivity: SensitivityLevel.Sensitive),
            Entry(Type, sensitivity: SensitivityLevel.Hidden));
        await Lists.SaveAsync(store, Other, Entry(Type));
        return draft.Id;
    }

    private static async Task SessionWritesAsync(IDocumentStore store, string admin, Guid id)
    {
        (string What, Action<Content> Edit)[] edits =
        [
            ("publish", c => c.Status = ContentStatus.Published),
            ("type change", c => c.ContentType = "page"),
            ("to members", c => c.Sensitivity = SensitivityLevel.Members),
            ("to sensitive", c => c.Sensitivity = SensitivityLevel.Sensitive),
            ("to public", c => c.Sensitivity = SensitivityLevel.Public),
            ("unpublish", c => c.Status = ContentStatus.Draft),
            ("publish again", c => c.Status = ContentStatus.Published),
        ];
        foreach (var (what, edit) in edits)
        {
            await Lists.EditAsync(store, id, edit);
            await SameAsync(admin, what);
        }

        await using var session = store.LightweightSession();
        session.Delete<Content>(id);
        await session.SaveChangesAsync(Ct);
        await SameAsync(admin, "delete");
    }

    /// <summary>A bulk insert loads by COPY and not by the statements a session sends.</summary>
    private static async Task BulkWritesAsync(IDocumentStore store, string admin)
    {
        var entries = Enumerable.Range(0, 20).Select(_ => Entry(Type)).ToArray();
        await store.BulkInsertAsync(Other, entries, cancellation: Ct);
        await SameAsync(admin, "bulk insert");

        foreach (var entry in entries.Take(5))
        {
            entry.Status = ContentStatus.Draft;
        }

        await store.BulkInsertAsync(Other, [.. entries, Entry(Type)], Weasel.Core.BulkInsertMode.OverwriteExisting, cancellation: Ct);
        await SameAsync(admin, "bulk overwrite");
    }

    private static async Task SqlWritesAsync(IDocumentStore store, string admin)
    {
        var id = Guid.NewGuid();
        var copy = "insert into public.mt_doc_contents (tenant_id, id, data) "
            + $"select tenant_id, '{id}', data from public.mt_doc_contents where tenant_id = '{Home}' "
            + "and list_status = 1 and list_sensitivity = 0 limit 1";
        (string What, string Sql)[] writes =
        [
            ("sql insert", copy),
            ("sql upsert", copy + " on conflict (tenant_id, id) do update set data = "
                + "jsonb_set(mt_doc_contents.data, '{Status}', '0')"),
            ("sql update", "update public.mt_doc_contents set data = jsonb_set(data, '{Status}', '1') "
                + $"where id = '{id}'"),
            ("no type", $"update public.mt_doc_contents set data = data - 'ContentType' where id = '{id}'"),
            ("sql delete", $"delete from public.mt_doc_contents where tenant_id = '{Home}' and list_type = 'page'"),
        ];
        foreach (var (what, sql) in writes)
        {
            await Lists.RawAsync(store, Home, sql);
            await SameAsync(admin, what);
        }
    }

    private static async Task UndoneWritesAsync(IDocumentStore store, string admin)
    {
        string Insert() => "insert into public.mt_doc_contents (tenant_id, id, data) "
            + $"select tenant_id, '{Guid.NewGuid()}', data from public.mt_doc_contents where tenant_id = '{Home}' "
            + "and list_status = 1 and list_sensitivity = 0 limit 1";
        var before = await SameAsync(admin, "before a rollback");

        await Lists.RawAsync(store, Home, $"begin; {Insert()}; rollback");
        (await SameAsync(admin, "rollback")).Should().Be(before);

        await Lists.RawAsync(store, Home,
            $"begin; {Insert()}; savepoint s; {Insert()}; rollback to savepoint s; {Insert()}; commit");
        (await SameAsync(admin, "savepoint rollback")).Should().NotBe(before);
    }

    private static async Task SaveChangeDeleteAsync(IDocumentStore store)
    {
        var entry = Entry(Type);
        await Lists.SaveAsync(store, Home, entry);
        await Lists.EditAsync(store, entry.Id, c => c.Status = ContentStatus.Draft);
        await using var session = store.LightweightSession();
        session.Delete<Content>(entry.Id);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>A change to a draft, which touches no total, so only a lock on the entries can hold it.</summary>
    private static async Task WriteRefusedAsync(IDocumentStore store, Guid draft)
    {
        await using var writer = await OpenAsync(store);
        await RunAsync(writer, "set lock_timeout = '1s'");

        var write = () => RunAsync(writer, $"update public.mt_doc_contents set data = data where id = '{draft}'");

        (await write.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
    }

    private static async Task<string> SameAsync(string admin, string what)
    {
        var kept = await ScalarAsync(admin, Kept);
        kept.Should().Be(await ScalarAsync(admin, Counted), what);
        return kept;
    }

    private static async Task<long> TotalAsync(IDocumentStore store, string tenant)
    {
        await using var session = store.QuerySession(tenant);
        var (_, total) = await PublicListSql.ReadAsync(session, Type, false, 0, 20, Ct);
        return total;
    }

    private static int Naming(Lists.Host host, string name) =>
        host.Log.Commands.Count(c => c.Sql.Contains(name, StringComparison.Ordinal));

    /// <summary>A direct write to the totals table that the guard lets in, as it does the rebuild's.</summary>
    private static string PastTheGuard(string sql) =>
        $"begin; set local barako.list_count_rebuild = 'on'; {sql}; commit";

    private static string Publish(Guid id) =>
        $"update public.mt_doc_contents set data = jsonb_set(data, '{{Status}}', '1') where id = '{id}'";

    private static async Task CommitAfterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await RunAsync(connection, sql);
        await transaction.CommitAsync(Ct);
    }

    private static async Task<NpgsqlConnection> OpenAsync(IDocumentStore store)
    {
        var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await RunAsync(connection, sql);
    }

    private static async Task<string> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<string> AsTenantAsync(IDocumentStore store, string tenant, string sql)
    {
        await using var connection = await OpenAsync(store);
        await RunAsync(connection, $"select set_config('app.tenant_id', '{tenant}', false)");
        await using var command = new NpgsqlCommand(sql, connection);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Polls, with a bound, until that session is waiting for a lock.</summary>
    private static async Task WaitForBlockedAsync(string admin, int processId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var blocked = await ScalarAsync(admin,
                $"select exists (select 1 from pg_locks where pid = {processId} and not granted)::text");
            if (blocked == "true")
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }

        throw new Xunit.Sdk.XunitException("The statement never waited for a lock.");
    }

    /// <summary>The tables read under an aggregate node of the statement's plan.</summary>
    private static async Task<List<string>> AggregatedAsync(
        IDocumentStore store, string sql, NpgsqlParameter[] parameters)
    {
        await using var connection = await OpenAsync(store);
        await RunAsync(connection, $"select set_config('app.tenant_id', '{Home}', false)");
        await using var explain = new NpgsqlCommand("EXPLAIN (FORMAT JSON) " + sql, connection);
        explain.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
        using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync(Ct))!);
        var tables = new List<string>();
        Walk(plan.RootElement[0].GetProperty("Plan"), false, tables);
        return tables.Distinct().ToList();
    }

    private static void Walk(JsonElement node, bool aggregated, List<string> tables)
    {
        aggregated |= node.GetProperty("Node Type").GetString() == "Aggregate";
        if (aggregated && node.TryGetProperty("Relation Name", out var relation))
        {
            tables.Add(relation.GetString()!);
        }

        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                Walk(child, aggregated, tables);
            }
        }
    }

    private static string PathOf(string file) => Path.Combine(RepoPaths.Root, "migrations", "6.0.0", file);

    /// <summary>Runs a migration file as the role the app connects as, in one transaction.</summary>
    private static async Task RunFileAsync(IDocumentStore store, string file)
    {
        await using var connection = await OpenAsync(store);
        await RunFileAsync(connection, file);
    }

    private static async Task RunFileAsync(NpgsqlConnection connection, string file)
    {
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await RunAsync(connection, await File.ReadAllTextAsync(PathOf(file), Ct));
        await transaction.CommitAsync(Ct);
    }
}
