using System.Text.RegularExpressions;
using barakoCMS.Extensions;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Infrastructure.Search;
using barakoCMS.Models;
using barakoCMS.Modules;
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
/// The tables and triggers of fast public search: absent until the command runs, kept in step with
/// every write after it, checked at start and removed by the rollback.
/// </summary>
[Collection("Integration2")]
public class SearchSignaturesSchemaTests
{
    private const string Type = "post";
    private const string Other = "acme";
    private const string Home = StorageConstants.DefaultTenantId;

    private const string Objects =
        "select ((select count(*) from pg_class where relname like 'barako\\_search%') "
        + "+ (select count(*) from pg_proc where proname like 'barako\\_search%') "
        + "+ (select count(*) from pg_trigger where tgname like 'barako\\_search%'))::text";

    private const string Columns = "tenant_id, id, list_type, list_status, list_sensitivity, list_created";

    /// <summary>How many rows differ between the entries and the signature rows, either way.</summary>
    private const string OutOfStep =
        "select count(*)::text from ("
        + "(select " + Columns + ", md5(data ->> 'SearchText')::uuid from public.mt_doc_contents "
        + "except select " + Columns + ", text_md5 from public.barako_search_sigs) "
        + "union all (select " + Columns + ", text_md5 from public.barako_search_sigs "
        + "except select " + Columns + ", md5(data ->> 'SearchText')::uuid from public.mt_doc_contents)) d";

    private const string Rows = "select count(*)::text from public.barako_search_sigs";

    /// <summary>The content table and everything named for barako beside it.</summary>
    private const string Shape = """
        select concat_ws(E'\n',
            (select string_agg(attname || ' ' || format_type(atttypid, atttypmod), ',' order by attnum)
             from pg_attribute where attrelid = 'public.mt_doc_contents'::regclass and attnum > 0 and not attisdropped),
            (select string_agg(indexdef, ',' order by indexname) from pg_indexes
             where schemaname = 'public' and tablename = 'mt_doc_contents'),
            (select string_agg(pg_get_triggerdef(oid) || tgenabled::text, ',' order by tgname)
             from pg_trigger where tgrelid = 'public.mt_doc_contents'::regclass),
            (select string_agg(proname, ',' order by proname) from pg_proc
             where pronamespace = 'public'::regnamespace and proname like 'barako%'),
            (select string_agg(relname, ',' order by relname) from pg_class
             where relnamespace = 'public'::regnamespace and relname like 'barako%'))
        """;

    private const string Policies =
        "select coalesce(string_agg(concat_ws(' ', c.relname, c.relrowsecurity, c.relforcerowsecurity, "
        + "pg_get_expr(p.polqual, p.polrelid)), ';' order by c.relname), '') "
        + "from pg_class c left join pg_policy p on p.polrelid = c.oid where c.oid = ";

    private readonly IntegrationTestFixture _factory;

    public SearchSignaturesSchemaTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_database_without_the_command_has_no_search_object(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = AdminOf(_factory, host);
        await SeedAsync(host.Store);

        (await host.App.RunBarakoCommandsAsync(["db-migrate"])).Should().Be(0);
        await host.App.ApplyMartenSchemaAsync();

        (await ScalarAsync(admin, Objects)).Should().Be("0");
        SearchSignatures.IsReady(host.Store).Should().BeFalse();
        (await SearchSignatures.ProblemsAsync(host.Store, Ct)).Should().BeNull("there is nothing to report");

        // db-dump writes every object of the schema, so what it says about the signature table has to run here too.
        var script = host.Store.Storage.Database.ToDatabaseScript();
        var policy = Regex.Match(script, @"DO \$optional\$.*?\$optional\$;", RegexOptions.Singleline).Value;
        policy.Should().Contain(SearchSignatures.Table);
        await ExecuteAsync(admin, policy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_command_installs_the_tables_and_makes_them_ready(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = AdminOf(_factory, host);
        await SeedAsync(host.Store);

        (await CommandAsync(host)).Code.Should().Be(0);
        await host.App.ApplyMartenSchemaAsync();

        SearchSignatures.IsReady(host.Store).Should().BeTrue();
        (await ScalarAsync(admin, Objects)).Should().NotBe("0");
        (await ScalarAsync(admin, OutOfStep)).Should().Be("0");
        (await ScalarAsync(admin, Rows)).Should().Be("4");
        (await ScalarAsync(admin, "select string_agg(version::text, ',') from public.barako_search_state"))
            .Should().Be("1");
        var content = await ScalarAsync(admin, Policies + "'public.mt_doc_contents'::regclass");
        (await ScalarAsync(admin, Policies + "'public.barako_search_sigs'::regclass"))
            .Should().Be(content.Replace("mt_doc_contents", "barako_search_sigs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Writes_after_the_install_add_move_and_drop_rows(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = AdminOf(_factory, host);
        var entries = await SeedAsync(host.Store);
        (await CommandAsync(host)).Code.Should().Be(0);

        await SaveAsync(host.Store, Home, Entry("added later"));
        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "other words");
        await Lists.EditAsync(host.Store, entries[1].Id, c => c.Status = ContentStatus.Archived);
        await using (var session = host.Store.LightweightSession(Other))
        {
            session.Delete<Content>(entries[2].Id);
            await session.SaveChangesAsync(Ct);
        }

        (await ScalarAsync(admin, OutOfStep)).Should().Be("0");
        (await ScalarAsync(admin, Rows)).Should().Be("4");

        // Triggers enabled ALWAYS fire under the replica role too, which a data loader may set.
        await ExecuteAsync(admin,
            "set session_replication_role = replica; "
            + "update public.mt_doc_contents set data = jsonb_set(data, '{SearchText}', '\"raw words\"')");
        (await ScalarAsync(admin, OutOfStep)).Should().Be("0");

        await ExecuteAsync(admin, "truncate public.mt_doc_contents");
        (await ScalarAsync(admin, Rows)).Should().Be("0");
    }

    [Fact]
    public async Task The_start_check_refuses_a_shape_it_cannot_use()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = AdminOf(_factory, host);
        await SeedAsync(host.Store);
        (await CommandAsync(host)).Code.Should().Be(0);
        await AssertReadyAsync(host.Store);

        await AssertRefusedAsync(host.Store, admin,
            "alter table public.mt_doc_contents disable trigger barako_search_sigs_upd",
            "alter table public.mt_doc_contents enable always trigger barako_search_sigs_upd",
            "trigger barako_search_sigs_upd");
        await AssertRefusedAsync(host.Store, admin,
            "alter table public.mt_doc_contents enable trigger barako_search_sigs_ins",
            "alter table public.mt_doc_contents enable always trigger barako_search_sigs_ins",
            "trigger barako_search_sigs_ins is missing or not enabled ALWAYS");
        await AssertRefusedAsync(host.Store, admin,
            "delete from public.barako_search_state",
            "insert into public.barako_search_state values (1)",
            "has not finished");
        await AssertRefusedAsync(host.Store, admin,
            "update pg_index set indisvalid = false where indexrelid = 'public.barako_search_sigs_idx_search'::regclass",
            "update pg_index set indisvalid = true where indexrelid = 'public.barako_search_sigs_idx_search'::regclass",
            "index barako_search_sigs_idx_search");
        var owner = await ScalarAsync(admin,
            "select quote_ident(pg_get_userbyid(relowner)) from pg_class where oid = 'public.barako_search_sigs'::regclass");
        await AssertRefusedAsync(host.Store, admin,
            $"revoke delete on public.barako_search_sigs from {owner}",
            $"grant delete on public.barako_search_sigs to {owner}",
            "lacks");
    }

    [Fact]
    public async Task A_superuser_install_leaves_the_app_role_able_to_save()
    {
        await using var host = await Lists.HostAsync(_factory, walled: true);
        var admin = AdminOf(_factory, host);
        var entries = await SeedAsync(host.Store);

        await ExecuteAsync(admin, $"begin; {SearchSignatures.InstallSql("public")}; commit");
        await SaveAsync(host.Store, Home, Entry("saved by the app role"));
        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "edited by the app role");

        (await ScalarAsync(admin, OutOfStep)).Should().Be("0");
        (await ScalarAsync(admin, Rows)).Should().Be("5");
        (await ScalarAsync(admin,
            "select count(distinct pg_get_userbyid(relowner))::text from pg_class where oid in "
            + "('public.mt_doc_contents'::regclass, 'public.barako_search_sigs'::regclass, "
            + "'public.barako_search_state'::regclass)")).Should().Be("1");
    }

    [Fact]
    public async Task A_start_puts_back_the_tenant_policy_of_the_signature_table()
    {
        await using var host = await Lists.HostAsync(_factory, walled: true);
        var admin = AdminOf(_factory, host);
        await SeedAsync(host.Store);
        (await CommandAsync(host)).Code.Should().Be(0);
        var expected = await ScalarAsync(admin, Policies + "'public.barako_search_sigs'::regclass");

        await ExecuteAsync(admin,
            "drop policy marten_tenant_isolation on public.barako_search_sigs; "
            + "alter table public.barako_search_sigs disable row level security");
        await host.App.ApplyMartenSchemaAsync();

        (await ScalarAsync(admin, Policies + "'public.barako_search_sigs'::regclass")).Should().Be(expected);
        (await AsTenantAsync(host.Store, Other, "select count(*)::text from public.barako_search_sigs")).Should().Be("1");
        (await AsTenantAsync(host.Store, Home, "select count(*)::text from public.barako_search_sigs")).Should().Be("3");
    }

    [Theory]
    [InlineData("rollback-content-search.sql")]
    [InlineData("rollback-content-list-columns.sql")]
    public async Task A_rollback_leaves_every_write_of_an_entry_working(string file)
    {
        await using var host = await Lists.HostAsync(_factory, walled: true);
        var admin = AdminOf(_factory, host);
        var entries = await SeedAsync(host.Store);
        var before = await ScalarAsync(admin, Shape);
        (await CommandAsync(host)).Code.Should().Be(0);

        await RunFileAsync(admin, file);
        await RunFileAsync(admin, file);

        (await ScalarAsync(admin,
            "select count(*)::text from pg_trigger where tgname like 'barako\\_search%'")).Should().Be("0");
        (await ScalarAsync(admin, Objects)).Should().Be("0");
        if (file == "rollback-content-search.sql")
        {
            (await ScalarAsync(admin, Shape)).Should().Be(before);
        }

        await SaveAsync(host.Store, Home, Entry("after the rollback"));
        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "after the rollback");
    }

    /// <summary>
    /// Revert to see it red: take the state delete out of the install, or the orphan delete or the update of a
    /// row that is there out of the rebuild.
    /// </summary>
    [Fact]
    public async Task Installing_again_after_edits_with_no_triggers_finds_the_new_words()
    {
        await using var host = await Lists.HostAsync(_factory, walled: true);
        var admin = AdminOf(_factory, host);
        var entries = await SeedAsync(host.Store);
        (await CommandAsync(host)).Code.Should().Be(0);
        await ExecuteAsync(admin, string.Concat(
            new[] { "ins", "upd", "del", "trunc" }.Select(
                t => $"drop trigger barako_search_sigs_{t} on public.mt_doc_contents;")));
        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "new words");
        await using (var session = host.Store.LightweightSession(Home))
        {
            session.Delete<Content>(entries[1].Id);
            await session.SaveChangesAsync(Ct);
        }

        await ExecuteAsync(admin, $"begin; {SearchSignatures.InstallSql("public")}; commit");

        (await ScalarAsync(admin, "select count(*)::text from public.barako_search_state")).Should().Be("0");
        (await ScalarAsync(admin, OutOfStep)).Should().Be("0");
        (await ScalarAsync(admin,
            "select string_agg(id::text, ',') from public.barako_search_sigs where sig_md5 is distinct from text_md5"))
            .Should().Be(entries[0].Id.ToString(), "the edited entry's old signature reads as stale");

        var (code, output) = await CommandAsync(host);

        code.Should().Be(0, output);
        output.Should().Contain("signed     1");
    }

    /// <summary>The refresh docs/migrations.md gives, on a database that has the signature rows.</summary>
    [Fact]
    public async Task The_documented_slug_key_refresh_runs_with_search_installed()
    {
        var docs = await File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "docs", "migrations.md"), Ct);
        var refresh = Regex.Match(docs, @"DO \$refresh\$.*?\$refresh\$;", RegexOptions.Singleline).Value;
        refresh.Should().NotBeEmpty();
        await using var host = await Lists.HostAsync(_factory, walled: true);
        var admin = AdminOf(_factory, host);
        await SeedAsync(host.Store);
        (await CommandAsync(host)).Code.Should().Be(0);

        await using var connection = host.Store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(refresh, connection);
        await command.ExecuteNonQueryAsync(Ct);

        (await ScalarAsync(admin, OutOfStep)).Should().Be("0");
        (await ScalarAsync(admin,
            "select string_agg(relforcerowsecurity::text, ',') from pg_class where oid in "
            + "('public.mt_doc_contents'::regclass, 'public.barako_search_sigs'::regclass)")).Should().Be("true,true");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Erasing_a_tenant_leaves_no_row(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = AdminOf(_factory, host);
        await SeedAsync(host.Store);
        (await CommandAsync(host)).Code.Should().Be(0);
        await using var scope = host.App.Services.CreateAsyncScope();
        var cleanup = scope.ServiceProvider.GetServices<ITenantEraseCleanup>()
            .Single(c => c.Name == "search signatures");

        await cleanup.CleanUpAsync(Other, 100, Ct);
        (await ScalarAsync(admin, Rows)).Should().Be("4", "a tenant that still has entries keeps its rows");

        // Entries removed with the trigger off leave rows only the cleanup can reach.
        await ExecuteAsync(admin,
            "alter table public.mt_doc_contents disable trigger barako_search_sigs_del; "
            + $"delete from public.mt_doc_contents where tenant_id = '{Other}'");
        await cleanup.CleanUpAsync(Other, 100, Ct);

        (await ScalarAsync(admin, $"{Rows} where tenant_id = '{Other}'")).Should().Be("0");
        (await ScalarAsync(admin, Rows)).Should().Be("3");
    }

    internal static Content Entry(string? words)
    {
        var entry = Lists.Entry(Type, new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc));
        entry.SearchText = words;
        return entry;
    }

    internal static Task SaveAsync(IDocumentStore store, string tenant, params Content[] entries) =>
        Lists.SaveAsync(store, tenant, entries);

    /// <summary>Three entries of the default tenant and then one of another, returned as two, one, one.</summary>
    internal static async Task<List<Content>> SeedAsync(IDocumentStore store)
    {
        await Lists.SeedTypeAsync(store, Home);
        await Lists.SeedTypeAsync(store, Other);
        var home = new[] { Entry("hello world"), Entry("Zebra crossing at Noon"), Entry(null) };
        var other = Entry("hello from the other tenant");
        await SaveAsync(store, Home, home);
        await SaveAsync(store, Other, other);
        return [home[0], home[1], other, home[2]];
    }

    internal static async Task<(int Code, string Output)> CommandAsync(Lists.Host host, params string[] args)
    {
        var output = new StringWriter();
        var configuration = host.App.Services.GetRequiredService<IConfiguration>();
        var code = await SearchSignaturesCommand.RunAsync(host.Store, configuration, args, output, Ct);
        return (code, output.ToString());
    }

    /// <summary>The host's own database as the superuser, which no tenant policy binds.</summary>
    internal static string AdminOf(IntegrationTestFixture factory, Lists.Host host) =>
        new NpgsqlConnectionStringBuilder(factory.ConnectionString)
        {
            Database = new NpgsqlConnectionStringBuilder(
                host.App.Configuration.GetConnectionString("DefaultConnection")).Database,
        }.ConnectionString;

    internal static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    internal static async Task<string> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<string> AsTenantAsync(IDocumentStore store, string tenant, string sql)
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using (var scope = new NpgsqlCommand("select set_config('app.tenant_id', @tenant, false)", connection))
        {
            scope.Parameters.AddWithValue("tenant", tenant);
            await scope.ExecuteNonQueryAsync(Ct);
        }

        await using var command = new NpgsqlCommand(sql, connection);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task RunFileAsync(string admin, string file)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "migrations", "6.0.0", file), Ct);
        await ExecuteAsync(admin, $"begin;\n{sql}\ncommit;");
    }

    private static async Task AssertReadyAsync(IDocumentStore store)
    {
        await ListColumns.CheckAsync(store, Ct);
        await SearchSignatures.CheckAsync(store, null, Ct);
        SearchSignatures.IsReady(store).Should().BeTrue();
    }

    private static async Task AssertRefusedAsync(
        IDocumentStore store, string admin, string breakIt, string mend, string reason)
    {
        await ExecuteAsync(admin, breakIt);
        await SearchSignatures.CheckAsync(store, null, Ct);
        SearchSignatures.IsReady(store).Should().BeFalse(breakIt);
        (await SearchSignatures.ProblemsAsync(store, Ct)).Should().ContainSingle().Which.Should().Contain(reason);

        await ExecuteAsync(admin, mend);
        await AssertReadyAsync(store);
    }
}
