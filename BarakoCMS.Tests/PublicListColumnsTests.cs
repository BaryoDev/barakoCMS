using System.Text.Json;
using barakoCMS.Extensions;
using barakoCMS.Features.Public;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Infrastructure.Viewers;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A plain public list read from the list columns, and a filtered one narrowed on them with the tenant
/// wall on, answer what the plain query answers. A database without the columns keeps the plain query,
/// and so does a filtered list with the wall off.
/// </summary>
[Collection("Integration2")]
public class PublicListColumnsTests
{
    private const string Index = "mt_doc_contents_idx_list";
    private const string Type = "post";
    private const string Other = "acme";

    /// <summary>The tenant id a request with no tenant header reads.</summary>
    private const string Home = JasperFx.StorageConstants.DefaultTenantId;

    /// <summary>Only the statement over the list columns names this.</summary>
    private const string Marker = "list_created";

    /// <summary>The type condition on the list columns.</summary>
    private const string Narrowing = "list_type = ";

    /// <summary>Lists that are not plain. Each matches at least one seeded entry.</summary>
    private static readonly string[] Filtered =
    [
        "filter[Title][eq]=hello",
        "filter[Title][ne]=hello",
        "filter[Title][contains]=ELL",
        "filter[Price][eq]=3",
        "filter[Price][ne]=3",
        "filter[Price][lt]=3",
        "filter[Price][lte]=3",
        "filter[Price][gt]=3",
        "filter[Price][gte]=3",
        "filter[Tags][has]=red",
        "filter[Labels][has]=a",
        "filter[Labels][eq]=a",
        "filter[Labels][ne]=a",
        "filter[Location][near]=6.5,124.8,50",
        "filter[Location][near]=6.5,124.8,50&sort=distance",
        "filter[Title][eq]=hello&filter[Price][gte]=2",
        "sort=Price",
        "sort=-Price",
        "changedSince=2026-01-01T00:05:00Z",
    ];

    private const string Shape =
        "select (select count(*) from pg_attribute where attrelid = 'public.mt_doc_contents'::regclass "
        + "and attname like 'list\\_%' and attgenerated = 's' and not attisdropped) = 4 "
        + "and coalesce((select indisvalid from pg_index "
        + "where indexrelid = to_regclass('public.mt_doc_contents_idx_list')), false)";

    private const string ListGone =
        "select not exists (select 1 from pg_attribute where attrelid = 'public.mt_doc_contents'::regclass "
        + "and attname like 'list\\_%' and not attisdropped) "
        + "and to_regclass('public.mt_doc_contents_idx_list') is null "
        + "and to_regprocedure('public.barako_list_created(text)') is null";

    private readonly IntegrationTestFixture _factory;

    public PublicListColumnsTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTime Day => new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_whole_answer_is_the_same_with_and_without_the_columns(bool walled)
    {
        await using var host = await HostAsync(_factory, walled);
        await SeedMixedAsync(host.Store, Home);
        await SeedMixedAsync(host.Store, Other);
        var asks = Asks(host.App);

        var indexed = await AnswersAsync(host, asks);
        var sentWithColumns = host.Log.Commands.Count(c => c.Sql.Contains(Marker, StringComparison.Ordinal));
        await ColumnsOffAsync(host.Store);
        var plain = await AnswersAsync(host, asks);

        sentWithColumns.Should().BeGreaterThan(20, "the first pass has to have read the columns");
        host.Log.Commands.Count(c => c.Sql.Contains(Marker, StringComparison.Ordinal)).Should().Be(sentWithColumns);
        for (var i = 0; i < asks.Count; i++)
        {
            var what = $"{asks[i].Url} tenant {asks[i].Tenant} member {asks[i].Viewer is not null}";
            indexed[i].Head.Should().Be(plain[i].Head, what);
            indexed[i].Body.Should().Equal(plain[i].Body, what);
        }

        // Thirteen published public entries, and one more for a viewer. Guards against two empty answers.
        Total(indexed[0]).Should().Be(13);
        Total(indexed[asks.FindIndex(a => a.Viewer is not null)]).Should().Be(14);
    }

    /// <summary>
    /// Kept apart from the byte comparison: a document with no creation time gets the time it was read.
    /// </summary>
    [Fact]
    public async Task An_entry_with_no_creation_time_keeps_its_place()
    {
        await using var host = await HostAsync(_factory, walled: false);
        await SeedTypeAsync(host.Store, Home);
        var entries = Enumerable.Range(0, 5).Select(i => Entry(Type, Day.AddMinutes(i))).ToArray();
        await SaveAsync(host.Store, Home, entries);
        await RawAsync(host.Store, Home,
            $"update public.mt_doc_contents set data = data - 'CreatedAt' where id = '{entries[2].Id}'");
        var asks = Enumerable.Range(1, 3).Select(page => new Ask($"/api/public/{Type}?pageSize=2&page={page}")).ToList();

        var indexed = await AnswersAsync(host, asks);
        await ColumnsOffAsync(host.Store);
        var plain = await AnswersAsync(host, asks);

        indexed.SelectMany(Ids).Should().Equal(plain.SelectMany(Ids)).And.HaveCount(5);
        indexed.Select(Total).Should().Equal(plain.Select(Total));
        Ids(indexed[0]).First().Should().Be(entries[2].Id, "a missing time sorts first, as it did");
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("?page=2&pageSize=1", true)]
    [InlineData("?page=9", true)]
    [InlineData("?filter[Title][eq]=hello", false)]
    [InlineData("?sort=Title", false)]
    [InlineData("?filter[Location][near]=6.5,124.8,50", false)]
    [InlineData("?changedSince=2020-01-01T00:00:00Z", false)]
    public async Task Only_a_plain_list_is_read_by_the_column_statement(string query, bool indexed)
    {
        await using var host = await HostAsync(_factory, walled: false);
        await SeedTypeAsync(host.Store, Home);
        await SaveAsync(host.Store, Home, Entry(Type, Day), Entry(Type, Day.AddMinutes(1)));

        var sent = await SentByAsync(host, $"/api/public/{Type}{query}");

        sent.Should().NotBeEmpty();
        sent.Any(sql => sql.Contains(Marker, StringComparison.Ordinal)).Should().Be(indexed);
    }

    [Fact]
    public async Task A_page_past_the_end_is_one_statement_with_the_columns()
    {
        await using var host = await HostAsync(_factory, walled: false);
        await SeedTypeAsync(host.Store, Home);
        await SaveAsync(host.Store, Home, Entry(Type, Day));

        (await SentByAsync(host, $"/api/public/{Type}?page=50")).Should().ContainSingle();
        await ColumnsOffAsync(host.Store);
        (await SentByAsync(host, $"/api/public/{Type}?page=50")).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_change_to_an_entry_shows_on_the_next_read()
    {
        await using var host = await HostAsync(_factory, walled: false);
        var first = Entry(Type, Day);
        var second = Entry(Type, Day.AddMinutes(1), ContentStatus.Draft);
        await SaveAsync(host.Store, Home, first, second);
        await AssertListAsync(host.Store, first.Id);

        await EditAsync(host.Store, second.Id, c => c.Status = ContentStatus.Published);
        await AssertListAsync(host.Store, second.Id, first.Id);

        await EditAsync(host.Store, first.Id, c => c.CreatedAt = Day.AddMinutes(2));
        await AssertListAsync(host.Store, first.Id, second.Id);

        await EditAsync(host.Store, first.Id, c => c.Status = ContentStatus.Draft);
        await AssertListAsync(host.Store, second.Id);

        await EditAsync(host.Store, second.Id, c => c.Sensitivity = SensitivityLevel.Sensitive);
        await AssertListAsync(host.Store);

        await EditAsync(host.Store, second.Id, c => c.Sensitivity = SensitivityLevel.Public);
        await AssertListAsync(host.Store, second.Id);
        await using (var session = host.Store.LightweightSession())
        {
            session.Delete<Content>(second.Id);
            await session.SaveChangesAsync(Ct);
        }

        await AssertListAsync(host.Store);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_list_is_read_through_the_index(bool walled)
    {
        await using var host = await HostAsync(_factory, walled);
        await SeedTypeAsync(host.Store, Home);
        var filler = Enumerable.Range(0, 3000).Select(i => Entry($"filler{i % 30}", Day.AddSeconds(i)));
        var listed = Enumerable.Range(0, 50).Select(i => Entry(Type, Day.AddSeconds(i)));
        await SaveAsync(host.Store, Home, [.. filler, .. listed]);
        await SentByAsync(host, $"/api/public/{Type}?pageSize=5");
        var sent = host.Log.RawCommands.Last(c => c.Sql.Contains(Marker, StringComparison.Ordinal));

        var (plan, bound) = await PlanAsync(host.Store, sent);

        bound.Should().Be(walled);
        plan.Should().Contain(Index);
        plan.Split('\n').Should().Contain(
            line => line.Contains("Index Cond:", StringComparison.Ordinal)
                    && line.Contains("tenant_id", StringComparison.Ordinal)
                    && line.Contains("list_type", StringComparison.Ordinal)
                    && line.Contains("list_status", StringComparison.Ordinal),
            "plan was:\n{0}", plan);
        plan.Contains("app.tenant_id", StringComparison.Ordinal).Should().Be(walled, "plan was:\n{0}", plan);
    }

    /// <summary>
    /// Only the wall adds the conditions. Without it the columns have to leave each statement as it was.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_filtered_list_answers_the_same_with_and_without_the_columns(bool walled)
    {
        await using var host = await HostAsync(_factory, walled);
        await SeedFilterableAsync(host.Store, Home);
        await SeedFilterableAsync(host.Store, Other);
        var asks = FilteredAsks(host.App);

        var ready = new List<Answer>();
        var sent = new List<string>();
        foreach (var ask in asks)
        {
            var before = host.Log.Commands.Count;
            ready.AddRange(await AnswersAsync(host, [ask]));
            var statements = ContentSince(host, before);
            var asked = $"{ask.Url} tenant {ask.Tenant} member {ask.Viewer is not null} with the wall {walled}";
            statements.Should().NotBeEmpty(asked)
                .And.OnlyContain(sql => sql.Contains(Narrowing, StringComparison.Ordinal) == walled, asked);
            sent.AddRange(statements);
        }

        await ColumnsOffAsync(host.Store);
        var beforePlain = host.Log.Commands.Count;
        var plain = await AnswersAsync(host, asks);
        var plainSent = ContentSince(host, beforePlain);

        plainSent.Should().NotBeEmpty()
            .And.OnlyContain(sql => !sql.Contains(Narrowing, StringComparison.Ordinal));
        if (!walled)
        {
            sent.Should().Equal(plainSent);
        }

        for (var i = 0; i < asks.Count; i++)
        {
            var what = $"{asks[i].Url} tenant {asks[i].Tenant} member {asks[i].Viewer is not null}";
            ready[i].Head.Should().Be(plain[i].Head, what);
            ready[i].Body.Should().Equal(plain[i].Body, what);
            // An empty answer on both sides would prove nothing.
            (Total(ready[i]) > 0).Should().Be(!asks[i].Url.Contains("nobody", StringComparison.Ordinal), what);
        }

        // Nine published public entries of the type, and one more for a viewer.
        var all = asks.FindIndex(a => a.Url.EndsWith("?sort=Price", StringComparison.Ordinal));
        var viewed = asks.FindIndex(
            a => a.Url.EndsWith("?sort=Price", StringComparison.Ordinal) && a.Viewer is not null);
        Total(ready[all]).Should().Be(9);
        Total(ready[viewed]).Should().Be(10);
    }

    /// <summary>
    /// A filter compares jsonb, which row level security keeps out of an index condition, so the type
    /// and status reach the index only through the list columns.
    /// </summary>
    [Fact]
    public async Task A_filtered_list_is_narrowed_through_the_index_with_the_wall_on()
    {
        await using var host = await HostAsync(_factory, walled: true);
        await SeedTypeAsync(host.Store, Home);
        var filler = Enumerable.Range(0, 3000).Select(i => Entry($"filler{i % 30}", Day.AddSeconds(i)));
        var listed = Enumerable.Range(0, 50).Select(i => Entry(Type, Day.AddSeconds(i)));
        await SaveAsync(host.Store, Home, [.. filler, .. listed]);
        await SentByAsync(host, $"/api/public/{Type}?filter[Title][eq]=hello&pageSize=5");
        var sent = host.Log.RawCommands.Last(c => c.Sql.Contains("jsonb_each", StringComparison.Ordinal));

        var (plan, bound) = await PlanAsync(host.Store, sent, "VERBOSE, FORMAT JSON");

        bound.Should().BeTrue();
        using var json = JsonDocument.Parse(plan);
        IndexConditions(json.RootElement[0].GetProperty("Plan")).Should().ContainSingle("plan was:\n{0}", plan)
            .Which.Should().Contain("tenant_id").And.Contain("list_type").And.Contain("list_status");
    }

    /// <summary>
    /// Each change leaves a database an upgrade can meet: one that ran the slug key file only, a 5.x
    /// one, and two where part of the list shape is missing.
    /// </summary>
    [Theory]
    [InlineData("rollback-content-list-columns.sql")]
    [InlineData("rollback-content-list-columns.sql rollback-content-slug-key.sql")]
    [InlineData("drop index public.mt_doc_contents_idx_list")]
    [InlineData("alter table public.mt_doc_contents drop column list_created")]
    public async Task A_database_short_of_the_columns_keeps_the_plain_query_until_db_migrate(string change)
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using (var first = await SlugLookupIndexTests.StartAsync(database.ConnectionString))
        {
            (await database.IsTrueAsync(Shape)).Should().BeTrue("a new database has the columns and the index");
            await SaveAsync(first.Services.GetRequiredService<IDocumentStore>(), Home, Entry(Type, Day));
        }

        await ChangeAsync(database, change);
        if (change.StartsWith("rollback-", StringComparison.Ordinal))
        {
            (await database.IsTrueAsync(ListGone)).Should().BeTrue("the rollback removes the columns, the index and the function");
        }

        // The first start recorded every file as done. A database that has not met a file has no row for it.
        var unmet = "'6.0.0/content-list-columns', '6.0.0/content-list-counts', '6.0.0/content-list-vacuum'"
            + (change.Contains("slug-key", StringComparison.Ordinal) ? ", '6.0.0/content-slug-key'" : "");
        await database.ExecuteAsync($"delete from public.barako_migrations where owner = 'core' and id in ({unmet})");
        await using (var before = await SlugLookupIndexTests.StartAsync(database.ConnectionString))
        {
            var store = before.Services.GetRequiredService<IDocumentStore>();
            ListColumns.IsReady(store).Should().BeFalse();
            (await database.IsTrueAsync(Shape)).Should().BeFalse("a start never adds a column to a table it did not create");
            (await before.RunBarakoCommandsAsync(["db-migrate"])).Should().Be(0);
        }

        (await database.IsTrueAsync(Shape)).Should().BeTrue();
        var ledger = await database.LedgerAsync();
        ledger.Should().Contain("core/6.0.0/content-list-columns applied")
            .And.Contain("core/6.0.0/content-list-counts applied")
            .And.Contain("core/6.0.0/content-list-vacuum applied");
        // Only here was the row removed, so only here can db-migrate have written it.
        if (change.Contains("slug-key", StringComparison.Ordinal))
        {
            ledger.Should().Contain("core/6.0.0/content-slug-key baselined", "one file rewrote the table and added both");
        }

        await using var after = await SlugLookupIndexTests.StartAsync(database.ConnectionString);
        ListColumns.IsReady(after.Services.GetRequiredService<IDocumentStore>()).Should().BeTrue();
        ListTotals.IsReady(after.Services.GetRequiredService<IDocumentStore>()).Should().BeTrue();
    }

    /// <summary>
    /// With the wall off on purpose: with it on, row level security hides the other tenant's row and
    /// this passes whatever the statement says.
    /// </summary>
    [Fact]
    public async Task An_id_two_tenants_share_is_listed_once_by_each()
    {
        await using var host = await HostAsync(_factory, walled: false);
        var id = Guid.NewGuid();
        foreach (var tenant in new[] { Home, Other })
        {
            var entry = Entry(Type, Day);
            entry.Id = id;
            entry.Data["Title"] = tenant;
            await SaveAsync(host.Store, tenant, entry);
        }

        foreach (var tenant in new[] { Home, Other })
        {
            await using var session = host.Store.QuerySession(tenant);
            var (page, total) = await PublicListSql.ReadAsync(session, Type, false, 0, 20, Ct);

            page.Select(c => c.Data["Title"].ToString()).Should().Equal(tenant);
            total.Should().Be(1);
        }
    }

    /// <summary>
    /// The order of the page is the outer ORDER BY's. With the planner held to a hash join over
    /// sequential scans the rows come out as they were written, here oldest first. The statement
    /// without that line is run too, so the test fails if this setup stops telling the two apart.
    /// </summary>
    [Fact]
    public async Task The_page_keeps_its_order_when_the_join_does_not()
    {
        await using var host = await HostAsync(_factory, walled: false);
        await SeedTypeAsync(host.Store, Home);
        var entries = Enumerable.Range(0, 2000).Select(i => Entry(Type, Day.AddMinutes(i))).ToArray();
        await SaveAsync(host.Store, Home, entries);
        await SentByAsync(host, $"/api/public/{Type}?pageSize=5");
        var sent = host.Log.RawCommands.Last(c => c.Sql.Contains(Marker, StringComparison.Ordinal));
        var newest = entries.TakeLast(5).Reverse().Select(e => e.Id).ToArray();

        (await HashJoinedAsync(host.Store, sent.Sql, sent.Parameters)).Should().Equal(newest);

        var unordered = sent.Sql[..sent.Sql.LastIndexOf("ORDER BY", StringComparison.Ordinal)];
        (await HashJoinedAsync(host.Store, unordered, sent.Parameters))
            .Should().BeEquivalentTo(newest)
            .And.NotEqual(newest, "a setup that keeps the order without the line proves nothing about it");
    }

    /// <summary>
    /// Each change breaks one condition of the start check and leaves the others true: a column that
    /// is not generated, an index a concurrent build left invalid, and a function this role may not call.
    /// </summary>
    [Theory]
    [InlineData("column")]
    [InlineData("index")]
    [InlineData("function")]
    public async Task The_start_check_refuses_a_shape_it_cannot_use(string broken)
    {
        await using var host = await HostAsync(_factory, walled: false);
        await SaveAsync(host.Store, Home, Entry(Type, Day), Entry(Type, Day.AddMinutes(1)));

        await BreakAsync(host.Store, broken);
        await ListColumns.CheckAsync(host.Store, Ct);

        ListColumns.IsReady(host.Store).Should().BeFalse();
    }

    private static async Task BreakAsync(IDocumentStore store, string broken)
    {
        switch (broken)
        {
            case "column":
                // Dropping the column drops the index, which is made again so only the column is wrong.
                await RawAsync(store, Home,
                    "alter table public.mt_doc_contents drop column list_created;"
                    + "alter table public.mt_doc_contents add column list_created timestamp;"
                    + $"create index {Index} on public.mt_doc_contents "
                    + "(tenant_id, list_type, list_status, list_created desc, id) include (list_sensitivity)");
                break;
            case "index":
                // Two entries of one type, so the unique build fails and leaves the index there, invalid.
                await RawAsync(store, Home, $"drop index public.{Index}");
                var build = () => RawAsync(store, Home,
                    $"create unique index concurrently {Index} on public.mt_doc_contents (list_type)");
                (await build.Should().ThrowAsync<PostgresException>())
                    .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
                break;
            case "function":
                await RawAsync(store, Home,
                    "revoke execute on function public.barako_list_created(text) from public, current_user");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(broken), broken, null);
        }
    }

    /// <summary>The ids a list statement answers with only a hash join over sequential scans left to it.</summary>
    private static async Task<List<Guid>> HashJoinedAsync(
        IDocumentStore store, string sql, NpgsqlParameter[] parameters)
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var settings = new NpgsqlCommand(
            "analyze public.mt_doc_contents; set local enable_mergejoin = off; set local enable_indexscan = off; "
            + "set local enable_indexonlyscan = off; set local enable_bitmapscan = off; "
            + "set local max_parallel_workers_per_gather = 0", connection, transaction))
        {
            await settings.ExecuteNonQueryAsync(Ct);
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    /// <summary>Loads and saves, so the write carries the version the store checks.</summary>
    internal static async Task EditAsync(IDocumentStore store, Guid id, Action<Content> edit)
    {
        await using var session = store.LightweightSession();
        var entry = await session.LoadAsync<Content>(id, Ct);
        edit(entry!);
        session.Store(entry!);
        await session.SaveChangesAsync(Ct);
    }

    private static async Task ChangeAsync(MigrationScratchDatabase database, string change)
    {
        if (!change.StartsWith("rollback-", StringComparison.Ordinal))
        {
            await database.ExecuteAsync(change);
            return;
        }

        foreach (var file in change.Split(' '))
        {
            await database.ExecuteAsync(
                await File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "migrations", "6.0.0", file), Ct));
        }
    }

    internal sealed record Ask(string Url, string? Tenant = null, string? Viewer = null);

    internal sealed record Answer(string Head, byte[] Body);

    internal sealed record Host(WebApplication App, HttpClient Client, CapturingMartenLogger Log) : IAsyncDisposable
    {
        public IDocumentStore Store => App.Services.GetRequiredService<IDocumentStore>();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }

    /// <summary>A started host on its own database, owned by a role the tenant wall binds when it is on.</summary>
    internal static async Task<Host> HostAsync(IntegrationTestFixture factory, bool walled)
    {
        var log = new CapturingMartenLogger();
        var app = await EnforcedDatabaseHost.BuildAsync(
            factory.ConnectionString, Ct, modules => modules.Discover = false,
            services => services.ConfigureMarten(options => options.Logger(log)),
            new Dictionary<string, string?>
            {
                [DatabaseTenancy.EnabledKey] = walled ? "true" : "false",
                ["RateLimiting:Global:PermitLimit"] = "100000",
            });
        app.UseBarakoCMS();
        await app.StartAsync(Ct);
        ListColumns.IsReady(app.Services.GetRequiredService<IDocumentStore>()).Should().BeTrue();
        return new Host(app, app.GetTestClient(), log);
    }

    /// <summary>Each tenant, anonymous and as a viewer of it.</summary>
    private static (string? Tenant, string? Viewer)[] Audiences(WebApplication app)
    {
        string Viewer(string tenant) => ViewerToken.Create(
            app.Services.GetRequiredService<IJwtMinter>(), app.Services.GetRequiredService<IConfiguration>(),
            tenant, "member-1").Token;

        return [(null, null), (null, Viewer(Tenant.DefaultSlug)), (Other, null), (Other, Viewer(Other))];
    }

    internal static List<Ask> Asks(WebApplication app)
    {
        var asks = new List<Ask>();
        foreach (var (tenant, viewer) in Audiences(app))
        {
            // The default page, then three at a time to the partial last page and past the end.
            asks.Add(new Ask($"/api/public/{Type}", tenant, viewer));
            asks.AddRange(Enumerable.Range(1, 6)
                .Select(page => new Ask($"/api/public/{Type}?pageSize=3&page={page}", tenant, viewer)));
            asks.Add(new Ask($"/api/public/{Type}?pageSize=3&page=21474837", tenant, viewer));
            asks.Add(new Ask("/api/public/empty", tenant, viewer));
            asks.Add(new Ask("/api/public/empty?page=2", tenant, viewer));
            asks.Add(new Ask("/api/public/nothing", tenant, viewer));
            asks.Add(new Ask("/api/public/Post", tenant, viewer));
        }

        return asks;
    }

    private static List<Ask> FilteredAsks(WebApplication app)
    {
        var asks = new List<Ask>();
        foreach (var (tenant, viewer) in Audiences(app))
        {
            // The first page, a later one, and past the end. The last filter matches nothing.
            foreach (var filter in Filtered.Append("filter[Title][eq]=nobody"))
            {
                asks.Add(new Ask($"/api/public/{Type}?{filter}", tenant, viewer));
                asks.Add(new Ask($"/api/public/{Type}?{filter}&pageSize=2&page=2", tenant, viewer));
                asks.Add(new Ask($"/api/public/{Type}?{filter}&page=50", tenant, viewer));
            }
        }

        return asks;
    }

    internal static async Task<List<Answer>> AnswersAsync(Host host, IReadOnlyList<Ask> asks)
    {
        var answers = new List<Answer>();
        foreach (var ask in asks)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ask.Url);
            request.Headers.Add("X-Correlation-ID", "list-columns");
            if (ask.Tenant is not null)
            {
                request.Headers.Add(TenantResolutionMiddleware.TenantHeader, ask.Tenant);
            }

            if (ask.Viewer is not null)
            {
                request.Headers.Add(ViewerToken.Header, ask.Viewer);
            }

            using var response = await host.Client.SendAsync(request, Ct);
            var body = await response.Content.ReadAsByteArrayAsync(Ct);
            var headers = response.Headers.Concat(response.Content.Headers)
                .Where(h => h.Key != "Date")
                .OrderBy(h => h.Key, StringComparer.Ordinal)
                .Select(h => $"{h.Key}: {string.Join(", ", h.Value)}");
            answers.Add(new Answer($"{(int)response.StatusCode}\n{string.Join('\n', headers)}", body));
        }

        return answers;
    }

    internal static int Total(Answer answer) =>
        JsonDocument.Parse(answer.Body).RootElement.GetProperty("totalItems").GetInt32();

    private static List<Guid> Ids(Answer answer) =>
        JsonDocument.Parse(answer.Body).RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetGuid())
            .ToList();

    /// <summary>The statements one request sent for this type's entries.</summary>
    internal static async Task<List<string>> SentByAsync(Host host, string url)
    {
        var before = host.Log.Commands.Count;
        using var response = await host.Client.GetAsync(url, Ct);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync(Ct));
        return ContentSince(host, before);
    }

    /// <summary>The statements on entries of the listed type, after the first <paramref name="before"/>.</summary>
    private static List<string> ContentSince(Host host, int before) => host.Log.Commands.Skip(before)
        .Where(c => c.Sql.Contains("mt_doc_contents ", StringComparison.Ordinal) && c.Parameters.Contains(Type))
        .Select(c => c.Sql)
        .ToList();

    internal static Content Entry(
        string type, DateTime createdAt, ContentStatus status = ContentStatus.Published,
        SensitivityLevel sensitivity = SensitivityLevel.Public) => new()
    {
        Id = Guid.NewGuid(),
        ContentType = type,
        Status = status,
        Sensitivity = sensitivity,
        CreatedAt = createdAt,
        UpdatedAt = createdAt,
        Data = new() { ["Title"] = "hello", ["Slug"] = $"s-{Guid.NewGuid():n}" },
    };

    internal static async Task SaveAsync(IDocumentStore store, string tenant, params Content[] entries)
    {
        await using var session = store.LightweightSession(tenant);
        session.Store(entries);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>The types a list is asked for, and the tenant itself when it is not the default.</summary>
    internal static async Task SeedTypeAsync(IDocumentStore store, string tenant, params FieldDefinition[] more)
    {
        if (tenant != Home)
        {
            await using var registry = store.LightweightSession();
            registry.Store(new Tenant { Id = Guid.NewGuid(), Slug = tenant, Name = tenant, Status = TenantStatus.Active });
            await registry.SaveChangesAsync(Ct);
        }

        await using var session = store.LightweightSession(tenant);
        foreach (var name in new[] { Type, "empty" })
        {
            session.Store(new ContentTypeDefinition
            {
                Id = Guid.NewGuid(), Name = name, DisplayName = name, IsPubliclyDeliverable = true,
                Fields =
                [
                    new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" },
                    new FieldDefinition { Name = "Slug", DisplayName = "Slug", Type = "slug" },
                    new FieldDefinition { Name = "Location", DisplayName = "Location", Type = "geopoint" },
                    .. more,
                ],
            });
        }

        await session.SaveChangesAsync(Ct);
    }

    /// <summary>
    /// Every status at every sensitivity, six entries on one creation time, six apart only in the
    /// seventh digit, three whose stored status or sensitivity is missing or null, and near-miss types.
    /// </summary>
    internal static async Task SeedMixedAsync(IDocumentStore store, string tenant)
    {
        await SeedTypeAsync(store, tenant);
        var entries = Enum.GetValues<ContentStatus>()
            .SelectMany(status => Enum.GetValues<SensitivityLevel>().Select(level => (status, level)))
            .Select((pair, i) => Entry(Type, Day.AddMinutes(i), pair.status, pair.level))
            .ToList();
        entries.AddRange(Enumerable.Range(0, 6).Select(_ => Entry(Type, Day.AddHours(1))));
        entries.AddRange(Enumerable.Range(0, 6).Select(i => Entry(Type, Day.AddHours(2).AddTicks(i))));
        entries.Add(Entry("Post", Day.AddHours(3)));
        entries.Add(Entry("other", Day.AddHours(3)));
        var odd = Enumerable.Range(0, 3).Select(i => Entry(Type, Day.AddMinutes(30 + i))).ToArray();
        await SaveAsync(store, tenant, [.. entries, .. odd]);
        await BlankAsync(store, tenant, odd);
    }

    /// <summary>Takes the stored status off the first, and the stored sensitivity off the other two.</summary>
    private static Task BlankAsync(IDocumentStore store, string tenant, Content[] odd) => RawAsync(store, tenant,
        $"update public.mt_doc_contents set data = data - 'Status' where id = '{odd[0].Id}';"
        + $"update public.mt_doc_contents set data = data - 'Sensitivity' where id = '{odd[1].Id}';"
        + "update public.mt_doc_contents set data = jsonb_set(data, '{Sensitivity}', 'null') "
        + $"where id = '{odd[2].Id}'");

    /// <summary>
    /// The listed type with each filtered field held, missing and JSON null, at every status and
    /// sensitivity, three rows with no stored status or sensitivity, and near-miss types.
    /// </summary>
    private static async Task SeedFilterableAsync(IDocumentStore store, string tenant)
    {
        await SeedTypeAsync(store, tenant,
            new FieldDefinition { Name = "Price", DisplayName = "Price", Type = "number" },
            new FieldDefinition { Name = "Tags", DisplayName = "Tags", Type = "array" },
            new FieldDefinition { Name = "Labels", DisplayName = "Labels", Type = "choice", Multiple = true });
        var levels = Enum.GetValues<ContentStatus>()
            .SelectMany(status => Enum.GetValues<SensitivityLevel>().Select(level => (status, level)))
            .Select((pair, i) => Valued(Entry(Type, Day.AddMinutes(i), pair.status, pair.level), (i % 6) + 1));
        var held = Enumerable.Range(1, 6).Select(n => Valued(Entry(Type, Day.AddHours(1).AddMinutes(n)), n));
        var missing = Entry(Type, Day.AddHours(2));
        missing.Data.Remove("Title");
        var nulls = Entry(Type, Day.AddHours(3));
        foreach (var field in new[] { "Title", "Price", "Tags", "Labels", "Location" })
        {
            nulls.Data[field] = null!;
        }

        var odd = Enumerable.Range(0, 3).Select(i => Valued(Entry(Type, Day.AddMinutes(30 + i)), i + 1)).ToArray();
        var nearMisses = new[] { "Post", "other" }.Select(type => Valued(Entry(type, Day.AddHours(4)), 2));
        await SaveAsync(store, tenant, [.. levels, .. held, missing, nulls, .. odd, .. nearMisses]);
        await BlankAsync(store, tenant, odd);
    }

    private static Content Valued(Content entry, int n)
    {
        entry.Data["Title"] = n % 3 == 0 ? "other" : "hello";
        entry.Data["Price"] = n;
        entry.Data["Tags"] = new List<string> { n % 2 == 0 ? "red" : "blue" };
        entry.Data["Labels"] = new List<string> { n % 2 == 0 ? "a" : "b" };
        entry.Data["Location"] = new Dictionary<string, object> { ["lat"] = 6.5 + (n * 0.001), ["lng"] = 124.8 };
        return entry;
    }

    internal static async Task RawAsync(IDocumentStore store, string tenant, string sql)
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using (var scope = new NpgsqlCommand("select set_config('app.tenant_id', @tenant, false)", connection))
        {
            scope.Parameters.AddWithValue("tenant", tenant);
            await scope.ExecuteNonQueryAsync(Ct);
        }

        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Renames the index, so the check at start answers no and the plain query is sent.</summary>
    private static async Task ColumnsOffAsync(IDocumentStore store)
    {
        await RawAsync(store, Home, $"alter index public.{Index} rename to {Index}_off");
        await ListColumns.CheckAsync(store, Ct);
        ListColumns.IsReady(store).Should().BeFalse();
    }

    private static async Task AssertListAsync(IDocumentStore store, params Guid[] expected)
    {
        await using var session = store.QuerySession();
        var (page, total) = await PublicListSql.ReadAsync(session, Type, false, 0, 20, Ct);

        page.Select(c => c.Id).Should().Equal(expected);
        total.Should().Be(expected.Length);
    }

    /// <summary>The index conditions of the plan nodes that read the list index.</summary>
    private static IEnumerable<string> IndexConditions(JsonElement node)
    {
        if (node.TryGetProperty("Index Name", out var name) && name.GetString() == Index)
        {
            yield return node.TryGetProperty("Index Cond", out var own) ? own.GetString()! : string.Empty;
        }

        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var nested in children.EnumerateArray().SelectMany(IndexConditions))
            {
                yield return nested;
            }
        }
    }

    private static async Task<(string Plan, bool Walled)> PlanAsync(
        IDocumentStore store, (string Sql, NpgsqlParameter[] Parameters) sent, string explainOptions = "VERBOSE")
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using (var vacuum = new NpgsqlCommand("vacuum (analyze) public.mt_doc_contents", connection))
        {
            await vacuum.ExecuteNonQueryAsync(Ct);
        }

        await using (var scope = new NpgsqlCommand("select set_config('app.tenant_id', @tenant, false)", connection))
        {
            scope.Parameters.AddWithValue("tenant", Home);
            await scope.ExecuteNonQueryAsync(Ct);
        }

        await using var bound = new NpgsqlCommand("select row_security_active('public.mt_doc_contents')", connection);
        var walled = (bool)(await bound.ExecuteScalarAsync(Ct))!;

        // VERBOSE, because the policy's setting is read once in an InitPlan that a plain plan does not show.
        await using var explain = new NpgsqlCommand($"EXPLAIN ({explainOptions}) " + sent.Sql, connection);
        explain.Parameters.AddRange(sent.Parameters);
        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            plan.Add(reader.GetString(0));
        }

        return (string.Join('\n', plan), walled);
    }
}
