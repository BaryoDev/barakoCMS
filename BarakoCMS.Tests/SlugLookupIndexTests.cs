using barakoCMS.Extensions;
using barakoCMS.Features.Public;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using System.Text.RegularExpressions;
using FluentAssertions;
using Marten;
using Marten.Linq.MatchesSql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The slug key column only narrows a lookup by slug: every answer is the one the query gave without
/// it, the lookup reads through the index, and a database that has no column keeps the old query.
/// </summary>
[Collection("Integration2")]
public class SlugLookupIndexTests
{
    private const string Index = "mt_doc_contents_idx_slug_key";

    private const string IndexExists =
        "select to_regclass('public.mt_doc_contents_idx_slug_key') is not null";

    private const string ColumnExists =
        "select exists (select 1 from information_schema.columns where table_schema = 'public' "
        + "and table_name = 'mt_doc_contents' and column_name = 'slug_key')";

    private const string FunctionsExist =
        "select to_regprocedure('public.barako_slug_key(text,text)') is not null "
        + "or to_regprocedure('public.barako_entry_slug_key(jsonb)') is not null";

    private const string PublicMayCall =
        "select has_function_privilege('public', 'public.barako_slug_key(text,text)', 'execute') "
        + "and has_function_privilege('public', 'public.barako_entry_slug_key(jsonb)', 'execute')";

    private readonly IntegrationTestFixture _factory;

    public SlugLookupIndexTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _factory.Services.GetRequiredService<IDocumentStore>();

    private static string Name(string prefix) => prefix + Guid.NewGuid().ToString("n")[..8];

    private static Content Entry(string type, Dictionary<string, object> data, ContentStatus status = ContentStatus.Published) => new()
    {
        Id = Guid.NewGuid(),
        ContentType = type,
        Status = status,
        Sensitivity = SensitivityLevel.Public,
        Data = data,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private static Dictionary<string, object> Slug(object value, string field = "Slug") => new() { [field] = value };

    private static async Task SaveAsync(IDocumentStore store, string tenant, params Content[] entries)
    {
        await using var session = store.LightweightSession(tenant);
        session.Store(entries);
        await session.SaveChangesAsync(Ct);
    }

    private static async Task<List<Guid>> FindAsync(IQuerySession session, string type, (string Sql, object[] Parameters) match)
    {
        var (sql, parameters) = match;
        var found = await session.Query<Content>()
            .Where(c => c.ContentType == type && c.MatchesSql(sql, parameters))
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToListAsync(Ct);
        return found.Select(c => c.Id).ToList();
    }

    private static readonly string[] Probes =
    [
        "alpha", "ALPHA", "Alpha", "mixed-case", "MIXED-CASE", "upper-field", "first", "second",
        "123", "true", "True", "null", "", "istanbul", "İstanbul", "i̇stanbul", "straße", "STRAẞE",
        "οδος", "ΟΔΟΣ", "οδοσ", "éclair", "ÉCLAIR", "100%", "100x", "a_b", "axb", "nothing-holds-this",
    ];

    private static Dictionary<string, object>[] OddShapes() =>
    [
        Slug("Alpha"),
        Slug("Mixed-Case", "slug"),
        Slug("upper-field", "SLUG"),
        new() { ["Slug"] = "first", ["slug"] = "second" },
        Slug(123),
        Slug(true),
        Slug(null!),
        Slug(string.Empty),
        Slug("İstanbul"),
        Slug("STRAẞE"),
        Slug("ΟΔΟΣ"),
        Slug("Éclair"),
        Slug("100%"),
        Slug("axb"),
        new() { ["Title"] = "no slug at all" },
    ];

    [Fact]
    public async Task The_narrowed_lookup_answers_what_the_plain_lookup_answers()
    {
        var type = Name("agree-");
        var tenant = Name("t-");
        var entries = OddShapes().Select(data => Entry(type, data)).ToList();
        entries.Add(Entry(type, Slug("alpha"), ContentStatus.Draft));
        var noData = Entry(type, []);
        entries.Add(noData);
        await SaveAsync(Store, tenant, [.. entries]);
        await SaveAsync(Store, tenant, Entry(Name("other-type-"), Slug("alpha")));
        var elsewhere = Entry(type, Slug("alpha"));
        await SaveAsync(Store, Name("t-"), elsewhere);
        await RewriteDataAsync(noData.Id, "data - 'Data'");

        await using var session = Store.QuerySession(tenant);
        var holding = 0;
        foreach (var probe in Probes)
        {
            var narrowed = DeliveryQuery.EntryBySlugSql(session, type, "Slug", probe);
            narrowed.Sql.Should().Contain("slug_key", "this database has the column, so the lookup uses it");

            var plain = await FindAsync(session, type, DeliveryQuery.FieldEqualsIgnoreCaseSql("Slug", probe));
            var answer = await FindAsync(session, type, narrowed);

            answer.Should().Equal(plain, "the column only narrows, for '{0}'", probe);
            answer.Should().NotContain(elsewhere.Id);
            if (answer.Count > 0)
            {
                holding++;
            }
        }

        holding.Should().BeGreaterThan(12, "the probes have to hit entries, or agreement proves nothing");
        (await FindAsync(session, type, DeliveryQuery.EntryBySlugSql(session, type, "Slug", "alpha")))
            .Should().HaveCount(2, "the published entry and the draft both hold it");
    }

    [Fact]
    public async Task The_key_lower_cases_the_content_type_and_the_slug()
    {
        await using var connection = new NpgsqlConnection(_factory.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "select public.barako_slug_key('Post', 'Hello') = public.barako_slug_key('post', 'HELLO')", connection);

        (await command.ExecuteScalarAsync(Ct)).Should().Be(true);
    }

    private async Task RewriteDataAsync(Guid id, string expression)
    {
        await using var connection = new NpgsqlConnection(_factory.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"update public.mt_doc_contents set data = {expression} where id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        (await command.ExecuteNonQueryAsync(Ct)).Should().Be(1);
    }

    [Fact]
    public async Task An_entry_whose_data_is_not_an_object_can_still_be_written()
    {
        var entry = Entry(Name("nodata-"), Slug("x"));
        await SaveAsync(Store, Name("t-"), entry);

        await RewriteDataAsync(entry.Id, "jsonb_set(data, '{Data}', 'null')");
        await RewriteDataAsync(entry.Id, "jsonb_set(data, '{Data}', '[1]')");
    }

    [Fact]
    public async Task An_entry_with_a_very_long_slug_and_type_is_saved_and_found()
    {
        // Four bytes a character and nothing to compress: the most an index row can be asked to hold.
        var random = new Random(1);
        string Wide(int length) => string.Concat(Enumerable.Range(0, length)
            .Select(_ => char.ConvertFromUtf32(random.Next(0x20000, 0x2A000))));
        var type = Name("long-") + Wide(560);
        var slug = Wide(1000);
        var tenant = Name("t-");
        var entry = Entry(type, Slug(slug));

        await SaveAsync(Store, tenant, entry);

        await using var session = Store.QuerySession(tenant);
        (await FindAsync(session, type, DeliveryQuery.EntryBySlugSql(session, type, "Slug", slug)))
            .Should().Equal(entry.Id);
    }

    [Fact]
    public async Task Slugs_that_share_a_key_are_told_apart()
    {
        var type = await SeedTypeAsync(_factory.Services);
        var shared = new string('a', 200);
        var one = Entry(type, Slug(shared + "-one"));
        var two = Entry(type, Slug(shared + "-two"));
        await SaveAsync(Store, JasperFx.StorageConstants.DefaultTenantId, one, two);
        await using (var connection = new NpgsqlConnection(_factory.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var keys = new NpgsqlCommand(
                "select count(distinct slug_key) from public.mt_doc_contents where data ->> 'ContentType' = @type", connection);
            keys.Parameters.AddWithValue("type", type);
            (await keys.ExecuteScalarAsync(Ct)).Should().Be(1L, "both entries have to sit under one key");
        }

        var client = _factory.CreateClient();
        foreach (var (entry, slug) in new[] { (one, shared + "-one"), (two, shared + "-two") })
        {
            var response = await client.GetAsync($"/api/public/{type}/{slug}", Ct);

            ((int)response.StatusCode).Should().Be(200);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain(entry.Id.ToString());
        }

        using var scope = _factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<IContentValidatorService>();
        (await validator.ValidateAsync(type, Slug(shared + "-three"))).IsValid.Should().BeTrue("no entry holds it");
        (await validator.ValidateAsync(type, Slug(shared + "-two"))).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task The_column_is_added_beside_the_plain_match_and_never_replaces_it()
    {
        await using var session = Store.QuerySession(Name("t-"));

        var (sql, parameters) = DeliveryQuery.EntryBySlugSql(session, "post", "sLuG", "hello");

        sql.Should().Contain("slug_key").And.Contain(DeliveryQuery.FieldEqualsIgnoreCaseSql("sLuG", "hello").Sql);
        parameters.Should().Equal("post", "hello", "sLuG", "hello");
    }

    [Fact]
    public async Task A_slug_field_of_another_name_keeps_the_plain_lookup()
    {
        var type = Name("url-");
        var tenant = Name("t-");
        var entry = Entry(type, Slug("here", "Url"));
        await SaveAsync(Store, tenant, entry);
        await using var session = Store.QuerySession(tenant);

        var match = DeliveryQuery.EntryBySlugSql(session, type, "Url", "HERE");

        match.Sql.Should().NotContain("slug_key");
        (await FindAsync(session, type, match)).Should().Equal(entry.Id);
    }

    [Fact]
    public async Task The_slug_route_and_the_uniqueness_check_both_send_the_narrowed_lookup()
    {
        var logger = new CapturingMartenLogger();
        var host = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.ConfigureMarten(o => o.Logger(logger))));
        var client = host.CreateClient();
        var type = await SeedTypeAsync(host.Services);
        await SaveAsync(host.Services.GetRequiredService<IDocumentStore>(), JasperFx.StorageConstants.DefaultTenantId,
            Entry(type, Slug("taken")));

        logger.Commands.Clear();
        var found = await client.GetAsync($"/api/public/{type}/TAKEN", Ct);
        var route = Narrowed(logger);
        logger.Commands.Clear();
        var missing = await client.GetAsync($"/api/public/{type}/nobody", Ct);
        var miss = Narrowed(logger);

        logger.Commands.Clear();
        using var scope = host.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<IContentValidatorService>();
        var (valid, errors) = await validator.ValidateAsync(type, Slug("Taken"));

        ((int)found.StatusCode).Should().Be(200);
        ((int)missing.StatusCode).Should().Be(404);
        valid.Should().BeFalse();
        errors.Should().ContainSingle().Which.Should().Contain("already used");
        route.Should().BeTrue("the slug route reads through the column");
        miss.Should().BeTrue("a missing slug is answered through the column too");
        Narrowed(logger).Should().BeTrue("the uniqueness check reads through the column");
    }

    private static bool Narrowed(CapturingMartenLogger logger) =>
        logger.Commands.Any(c => c.Sql.Contains("mt_doc_contents", StringComparison.Ordinal)
                                 && c.Sql.Contains("slug_key", StringComparison.Ordinal));

    private static async Task<string> SeedTypeAsync(IServiceProvider services)
    {
        var type = Name("slugroute-");
        using var scope = services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            IsPubliclyDeliverable = true,
            // A string, because the slug type takes lower case only and these probes are not.
            Fields = [new FieldDefinition { Name = "Slug", DisplayName = "Slug", Type = "string", Sensitivity = SensitivityLevel.Public }],
        });
        await session.SaveChangesAsync(Ct);
        return type;
    }

    /// <summary>Nothing in the database holds a slug unique, so two creates that both passed the check both save.</summary>
    [Fact]
    public async Task Two_creates_that_both_passed_the_check_are_both_saved()
    {
        var type = await SeedTypeAsync(_factory.Services);
        using var first = _factory.Services.CreateScope();
        using var second = _factory.Services.CreateScope();
        foreach (var scope in new[] { first, second })
        {
            var checkedBefore = await scope.ServiceProvider.GetRequiredService<IContentValidatorService>()
                .ValidateAsync(type, Slug("twice"));
            checkedBefore.IsValid.Should().BeTrue();
        }

        await Task.WhenAll(
            SaveAsync(Store, JasperFx.StorageConstants.DefaultTenantId, Entry(type, Slug("twice"))),
            SaveAsync(Store, JasperFx.StorageConstants.DefaultTenantId, Entry(type, Slug("twice"))));

        await using var session = Store.QuerySession();
        (await FindAsync(session, type, DeliveryQuery.EntryBySlugSql(session, type, "Slug", "twice")))
            .Should().HaveCount(2);
    }

    [Fact]
    public async Task The_published_lookup_reads_through_the_index()
    {
        var (plan, walled) = await PublishedLookupPlanAsync(Store, Name("t-"));

        AssertReadsTheKey(plan);
        walled.Should().BeFalse("the fixture connects as a superuser, which no policy binds");
        plan.Should().NotContain("app.tenant_id");
    }

    [Fact]
    public async Task The_published_lookup_reads_through_the_index_with_the_tenant_wall_on()
    {
        await using var app = await EnforcedDatabaseHost.BuildAsync(
            _factory.ConnectionString, Ct, modules => modules.Discover = false);

        var (plan, walled) = await PublishedLookupPlanAsync(app.Services.GetRequiredService<IDocumentStore>(), Name("t-"));

        AssertReadsTheKey(plan);
        walled.Should().BeTrue("the policy has to bind the role that asked for the plan");
        plan.Should().Contain("app.tenant_id", "the policy's condition has to be in the plan");
    }

    /// <summary>The index alone is not enough: its condition has to hold the tenant and the key.</summary>
    private static void AssertReadsTheKey(string plan)
    {
        plan.Should().Contain(Index);
        plan.Split('\n').Should().Contain(
            line => line.Contains("Index Cond:", StringComparison.Ordinal)
                    && line.Contains("tenant_id", StringComparison.Ordinal)
                    && line.Contains("slug_key", StringComparison.Ordinal),
            "plan was:\n{0}", plan);
    }

    /// <summary>The plan of the statement the slug route sends, over enough entries for the planner to choose.</summary>
    private static async Task<(string Plan, bool Walled)> PublishedLookupPlanAsync(IDocumentStore store, string tenant)
    {
        var type = Name("plan-");
        await SaveAsync(store, tenant, Enumerable.Range(0, 3000).Select(i => Entry(type, Slug($"post-{i}"))).ToArray());

        var logger = new CapturingMartenLogger();
        await using var session = store.QuerySession(tenant);
        session.Logger = logger;
        var (sql, parameters) = DeliveryQuery.EntryBySlugSql(session, type, "Slug", "post-7");
        var match = await PublicDelivery.PublishedFor(session, type, false)
            .Where(c => c.MatchesSql(sql, parameters))
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .FirstOrDefaultAsync(Ct);
        match.Should().NotBeNull();

        var sent = logger.RawCommands.Last(c => c.Sql.Contains("slug_key", StringComparison.Ordinal));
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using (var prepare = new NpgsqlCommand(
            "analyze public.mt_doc_contents; select set_config('app.tenant_id', @tenant, false)", connection))
        {
            prepare.Parameters.AddWithValue("tenant", tenant);
            await prepare.ExecuteNonQueryAsync(Ct);
        }

        await using var bound = new NpgsqlCommand("select row_security_active('public.mt_doc_contents')", connection);
        var walled = (bool)(await bound.ExecuteScalarAsync(Ct))!;

        // VERBOSE, because the policy's setting is read once in an InitPlan that a plain plan does not show.
        await using var explain = new NpgsqlCommand("EXPLAIN (VERBOSE) " + sent.Sql, connection);
        explain.Parameters.AddRange(sent.Parameters);
        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            plan.Add(reader.GetString(0));
        }

        return (string.Join('\n', plan), walled);
    }

    [Fact]
    public async Task An_upgraded_database_keeps_the_plain_lookup_until_the_migration_and_rolls_back()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        var tenant = Name("t-");
        var entry = Entry("post", Slug("Hello"));
        string[] fresh;
        await using (var first = await StartAsync(database.ConnectionString))
        {
            await SaveAsync(first.Services.GetRequiredService<IDocumentStore>(), tenant, entry);
            fresh = await ShapeAsync(database);
            await AssertLookupAsync(first, tenant, entry.Id, narrowed: true);
        }

        await database.ExecuteAsync(await MigrationAsync("rollback-content-slug-key.sql"));
        (await database.IsTrueAsync(ColumnExists)).Should().BeFalse();
        (await database.IsTrueAsync(IndexExists)).Should().BeFalse();
        (await database.IsTrueAsync(FunctionsExist)).Should().BeFalse();

        await using (var before = await StartAsync(database.ConnectionString))
        {
            (await database.IsTrueAsync(ColumnExists)).Should().BeFalse("a start never adds the column to a table it did not create");
            await AssertLookupAsync(before, tenant, entry.Id, narrowed: false);
            (await PendingAsync(before)).Should().BeEmpty();
        }

        var migration = await MigrationAsync("content-slug-key.sql");
        await database.ExecuteAsync(migration);
        await database.ExecuteAsync(migration);
        var migrated = await ShapeAsync(database);
        migrated.Should().HaveCount(4).And.Equal(fresh, "an upgraded database ends up as a new one");

        await using var after = await StartAsync(database.ConnectionString);
        (await ShapeAsync(database)).Should().Equal(migrated, "a second start changes nothing");
        (await PendingAsync(after)).Should().BeEmpty();
        await AssertLookupAsync(after, tenant, entry.Id, narrowed: true);
    }

    [Fact]
    public async Task A_database_with_the_column_and_no_index_keeps_the_plain_lookup()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        var tenant = Name("t-");
        var entry = Entry("post", Slug("Hello"));
        await using (var first = await StartAsync(database.ConnectionString))
        {
            await SaveAsync(first.Services.GetRequiredService<IDocumentStore>(), tenant, entry);
        }

        await database.ExecuteAsync("drop index public." + Index);
        await using var second = await StartAsync(database.ConnectionString);

        await AssertLookupAsync(second, tenant, entry.Id, narrowed: false);
    }

    [Fact]
    public async Task A_plain_column_of_the_same_name_with_the_index_keeps_the_plain_lookup() =>
        await AssertPlainLookupAfterAsync(
            "alter table public.mt_doc_contents drop column slug_key;"
            + "alter table public.mt_doc_contents add column slug_key text;"
            + $"create index {Index} on public.mt_doc_contents (tenant_id, slug_key)");

    [Fact]
    public async Task A_database_with_no_key_function_keeps_the_plain_lookup() =>
        await AssertPlainLookupAfterAsync("drop function public.barako_slug_key(text,text)");

    // What a failed concurrent build leaves behind: the index is there and Postgres will not read it.
    [Fact]
    public async Task A_database_with_an_invalid_index_keeps_the_plain_lookup() =>
        await AssertPlainLookupAfterAsync(
            $"update pg_index set indisvalid = false where indexrelid = 'public.{Index}'::regclass");

    /// <summary>A superuser passes every privilege check, so this asks as the role the tenant wall tests use.</summary>
    [Fact]
    public async Task A_role_that_may_not_call_the_key_function_keeps_the_plain_lookup()
    {
        await using var app = await EnforcedDatabaseHost.BuildAsync(
            _factory.ConnectionString, Ct, modules => modules.Discover = false);
        var store = app.Services.GetRequiredService<IDocumentStore>();
        var tenant = Name("t-");
        var entry = Entry("post", Slug("Hello"));
        // Saved first: the column is computed by the same function, so a write needs it too.
        await SaveAsync(store, tenant, entry);

        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        async Task CheckAfterAsync(string privilege)
        {
            await using var command = new NpgsqlCommand(privilege, connection);
            await command.ExecuteNonQueryAsync(Ct);
            await SlugKey.CheckAsync(store, Ct);
        }

        await CheckAfterAsync("revoke execute on function public.barako_slug_key(text,text) from public, current_user");
        await AssertLookupAsync(app, tenant, entry.Id, narrowed: false);

        await CheckAfterAsync("grant execute on function public.barako_slug_key(text,text) to public, current_user");
        await AssertLookupAsync(app, tenant, entry.Id, narrowed: true);
    }

    /// <summary>A database changed after its first start keeps the plain lookup on the next one.</summary>
    private async Task AssertPlainLookupAfterAsync(string change)
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        var tenant = Name("t-");
        var entry = Entry("post", Slug("Hello"));
        await using (var first = await StartAsync(database.ConnectionString))
        {
            await SaveAsync(first.Services.GetRequiredService<IDocumentStore>(), tenant, entry);
            await AssertLookupAsync(first, tenant, entry.Id, narrowed: true);
        }

        await database.ExecuteAsync(change);
        await using var second = await StartAsync(database.ConnectionString);

        await AssertLookupAsync(second, tenant, entry.Id, narrowed: false);
    }

    [Fact]
    public async Task Every_role_may_call_the_key_functions_when_new_functions_are_not_granted_by_default()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await database.ExecuteAsync("alter default privileges revoke execute on functions from public");

        await using (await StartAsync(database.ConnectionString))
        {
            (await database.IsTrueAsync(PublicMayCall)).Should().BeTrue("the schema apply grants it");
        }

        await database.ExecuteAsync(await MigrationAsync("rollback-content-slug-key.sql"));
        await database.ExecuteAsync(await MigrationAsync("content-slug-key.sql"));
        (await database.IsTrueAsync(PublicMayCall)).Should().BeTrue("the migration grants it");
    }

    [Fact]
    public async Task Db_assert_still_fails_on_anything_else_added_to_the_content_table()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using var app = await StartAsync(database.ConnectionString);
        var store = app.Services.GetRequiredService<IDocumentStore>();
        (await SlugKey.OtherExtrasAsync(store, Ct)).Should().BeEmpty("the slug column and its index belong there");

        await database.ExecuteAsync("alter table public.mt_doc_contents add column extra text");
        await database.ExecuteAsync("create index extra_idx on public.mt_doc_contents (id)");
        (await SlugKey.OtherExtrasAsync(store, Ct)).Should().BeEquivalentTo("column extra", "index extra_idx");

        var printed = new StringWriter();
        var error = Console.Error;
        Console.SetError(printed);
        try
        {
            (await app.RunBarakoCommandsAsync(["db-assert"])).Should().Be(1);
        }
        finally
        {
            Console.SetError(error);
        }

        printed.ToString().Should().Contain("index extra_idx");
    }

    /// <summary>The refresh docs/migrations.md gives, run as the app role with the wall on and no tenant set.</summary>
    [Fact]
    public async Task The_documented_refresh_rewrites_the_key_in_every_tenant_with_the_wall_on()
    {
        var docs = await File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "docs", "migrations.md"), Ct);
        var refresh = Regex.Match(docs, @"DO \$refresh\$.*?\$refresh\$;", RegexOptions.Singleline).Value;
        refresh.Should().NotBeEmpty();
        await using var app = await EnforcedDatabaseHost.BuildAsync(
            _factory.ConnectionString, Ct, modules => modules.Discover = false);
        var store = app.Services.GetRequiredService<IDocumentStore>();
        var type = Name("refresh-");
        var held = new[] { Name("t-"), Name("t-") }.Select(tenant => (Tenant: tenant, Entry: Entry(type, Slug("hello")))).ToList();
        foreach (var (tenant, entry) in held)
        {
            await SaveAsync(store, tenant, entry);
        }

        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        async Task<object?> RunAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync(Ct);
        }

        // A function that answers differently, as lower() may after a collation library upgrade.
        var original = (string)(await RunAsync("select pg_get_functiondef('public.barako_entry_slug_key(jsonb)'::regprocedure)"))!;
        await RunAsync("create or replace function public.barako_entry_slug_key(data jsonb) returns text "
                       + "language sql immutable as 'select ''stale''::text'");
        (await UpdateWithNoTenantAsync(connection)).Should().Be(0, "a statement with no tenant reaches no row");

        await RunAsync(refresh);
        foreach (var (tenant, _) in held)
        {
            await using var session = store.QuerySession(tenant);
            (await FindAsync(session, type, DeliveryQuery.EntryBySlugSql(session, type, "Slug", "hello"))).Should().BeEmpty();
        }

        await RunAsync(original);
        await RunAsync(refresh);
        foreach (var (tenant, entry) in held)
        {
            await using var session = store.QuerySession(tenant);
            (await FindAsync(session, type, DeliveryQuery.EntryBySlugSql(session, type, "Slug", "hello")))
                .Should().Equal(entry.Id);
        }

        (await RunAsync("select relforcerowsecurity from pg_class where oid = 'public.mt_doc_contents'::regclass"))
            .Should().Be(true, "the refresh puts the wall back");
    }

    // A connection that never named a tenant is refused by the policy. A pooled one that named a tenant before
    // keeps an empty setting, and matches no row.
    private static async Task<int> UpdateWithNoTenantAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("update public.mt_doc_contents set data = data", connection);
        try
        {
            return await command.ExecuteNonQueryAsync(Ct);
        }
        catch (PostgresException refused) when (refused.SqlState == PostgresErrorCodes.UndefinedObject)
        {
            return 0;
        }
    }

    private static async Task<string> MigrationAsync(string file) =>
        await File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "migrations", "6.0.0", file), Ct);

    /// <summary>A host as production runs it, under <c>AutoCreate.CreateOnly</c>, through the same start the image uses.</summary>
    internal static async Task<WebApplication> StartAsync(string connectionString)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connectionString,
            ["DATABASE_URL"] = string.Empty,
            ["JWT:Key"] = IntegrationTestFixture.JwtKey,
            ["JWT:Issuer"] = "BarakoTest",
            ["JWT:Audience"] = "BarakoClient",
            ["Connectors:Key"] = "test-connectors-key-that-is-its-own-and-long-enough",
            ["Seed:DemoContent"] = "false",
            [DatabaseTenancy.EnabledKey] = "false",
        });
        builder.Services.AddBarakoCMS(builder.Configuration, modules => modules.Discover = false);
        builder.Services.ConfigureMarten(o => o.AutoCreateSchemaObjects = JasperFx.AutoCreate.CreateOnly);

        var app = builder.Build();
        await app.ApplyMartenSchemaAsync();
        return app;
    }

    private static async Task AssertLookupAsync(WebApplication app, string tenant, Guid expected, bool narrowed)
    {
        await using var session = app.Services.GetRequiredService<IDocumentStore>().QuerySession(tenant);
        var match = DeliveryQuery.EntryBySlugSql(session, "post", "Slug", "hello");

        match.Sql.Contains("slug_key", StringComparison.Ordinal).Should().Be(narrowed);
        (await FindAsync(session, "post", match)).Should().Equal(expected);
    }

    /// <summary>What the schema apply would still change on the content table or the slug index.</summary>
    private static async Task<List<string>> PendingAsync(WebApplication app)
    {
        var database = app.Services.GetRequiredService<IDocumentStore>().Storage.Database;
        var migration = await database.CreateMigrationAsync(Ct);
        return migration.Deltas
            .Where(d => d.Difference != Weasel.Core.SchemaPatchDifference.None)
            .Select(d => d.SchemaObject.Identifier.Name)
            .Where(name => name is "mt_doc_contents" or Index)
            .ToList();
    }

    /// <summary>The column, the index and both functions, as the catalog holds them.</summary>
    private static async Task<string[]> ShapeAsync(MigrationScratchDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "select 'column ' || data_type || ' ' || generation_expression from information_schema.columns "
            + "where table_schema = 'public' and table_name = 'mt_doc_contents' and column_name = 'slug_key' "
            + "union all select indexdef from pg_indexes where schemaname = 'public' and indexname = '" + Index + "' "
            + "union all select pg_get_functiondef(p.oid) from pg_proc p where p.pronamespace = 'public'::regnamespace "
            + "and p.proname in ('barako_slug_key', 'barako_entry_slug_key') order by 1", connection);
        var shape = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            // The body keeps the line endings and indent of whoever wrote it, which says nothing.
            shape.Add(Regex.Replace(reader.GetString(0), @"\s+", " "));
        }

        return [.. shape];
    }
}
