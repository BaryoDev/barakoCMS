using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.AI;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// With pgvector, <c>GET /api/public/{type}/semantic</c> ranks in the database in one statement and gives the
/// answer the application's own ranking gave (#621). Every test runs the start step by hand, because the
/// fixture's hosts have the module off and so never run it on their own.
/// </summary>
/// <remarks>
/// The extension is created here and the vectors tables are dropped first, so a class that drops the
/// extension (it fails while a table depends on it) finds none, and each test starts from an empty table.
/// </remarks>
[Collection("Integration2")]
public class VectorSearchDatabaseTests(IntegrationTestFixture factory)
{
    private static readonly (string Slug, string Body)[] Entries =
    [
        ("solar", "photovoltaic renewable sunlight energy generation"),
        ("wind", "renewable wind turbine energy generation blades"),
        ("coffee", "espresso beans roast grinder barista"),
        ("tea", "tea leaves kettle steep"),
    ];

    private async Task<(WebApplicationFactory<Program> Host, HttpClient Admin, CapturingMartenLogger Logger)> ReadyHostAsync(
        Action<AiOptions>? configure = null)
    {
        await FreshAsync(factory.ConnectionString);
        var logger = new CapturingMartenLogger();
        var host = Host(factory, logger, configure);
        var search = await StartAsync(host.Services);
        search.State.Should().Be(VectorSearchState.Ready, "the pinned test image has pgvector 0.8 or later");
        return (host, await AdminClientAsync(host, factory), logger);
    }

    private static async Task<(List<(string Slug, double Score)> Hits, JsonElement Body)> SearchAsync(
        HttpClient client, string type, string query = Words, string extra = "limit=10")
    {
        var response = await client.GetAsync($"/api/public/{type}/semantic?q={Uri.EscapeDataString(query)}&{extra}", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var hits = body.GetProperty("results").EnumerateArray()
            .Select(r => (r.GetProperty("slug").GetString()!, r.GetProperty("score").GetDouble())).ToList();
        return (hits, body);
    }

    private static async Task IndexAsync(HttpClient admin, string type)
    {
        var response = await admin.PostAsync($"/api/ai/index/{type}", null, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private List<NpgsqlParameter[]> VectorStatements(CapturingMartenLogger logger, out List<string> texts)
    {
        var found = logger.RawCommands.Where(c => c.Sql.Contains("barako_ai_embedding_vectors_128") && c.Sql.Contains("ORDER BY")).ToList();
        texts = found.Select(c => c.Sql).ToList();
        return found.Select(c => c.Parameters).ToList();
    }

    [Fact]
    public async Task The_database_ranks_the_same_entries_in_the_same_order_as_the_application_does()
    {
        var (db, admin, _) = await ReadyHostAsync();
        var inMemory = Host(factory).CreateClient();
        var type = NewType();
        await SeedAsync(db.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);
        await IndexAsync(admin, type);

        foreach (var query in new[] { Words, "renewable wind turbine energy", "espresso roast grinder" })
        {
            var fromDatabase = await SearchAsync(db.CreateClient(), type, query);
            var fromMemory = await SearchAsync(inMemory, type, query);

            fromDatabase.Hits.Should().NotBeEmpty($"'{query}' matches an entry");
            fromDatabase.Hits.Select(h => h.Slug).Should().Equal(fromMemory.Hits.Select(h => h.Slug),
                $"the same entries in the same order for '{query}'");
            fromDatabase.Hits.Select(h => h.Score).Should().BeEquivalentTo(fromMemory.Hits.Select(h => h.Score),
                o => o.WithStrictOrdering().Using<double>(c => c.Subject.Should().BeApproximately(c.Expectation, 0.001)).WhenTypeIs<double>());
        }

        var unrelated = await SearchAsync(db.CreateClient(), type, "zebra giraffe savanna");
        unrelated.Hits.Should().BeEmpty("a match under the similarity floor is dropped by the distance cap as well");
    }

    [Fact]
    public async Task Entries_past_the_scan_limit_are_ranked_and_the_answer_is_not_truncated()
    {
        const int entries = 8;
        var (db, admin, _) = await ReadyHostAsync(o => o.SemanticSearchScanLimit = 3);
        var inMemory = Host(factory, null, o => o.SemanticSearchScanLimit = 3).CreateClient();
        var type = NewType();
        await SeedAsync(db.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type,
            Enumerable.Range(0, entries).Select(i => ($"solar-{i}", Words)).ToArray());
        await IndexAsync(admin, type);

        var fromDatabase = await SearchAsync(db.CreateClient(), type, extra: "limit=20");
        var fromMemory = await SearchAsync(inMemory, type, extra: "limit=20");

        fromDatabase.Hits.Should().HaveCount(entries, "the database ranks every entry, not the first three");
        fromDatabase.Body.GetProperty("truncated").GetBoolean().Should().BeFalse();
        fromMemory.Hits.Should().HaveCount(3, "the control: the application's scan stops at the limit");
        fromMemory.Body.GetProperty("truncated").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task One_statement_ranks_and_it_names_the_tenant_the_type_the_model_and_the_limit()
    {
        var (host, admin, logger) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);
        await IndexAsync(admin, type);
        var client = host.CreateClient();
        (await client.GetAsync("/api/public/gate-warmup", Ct)).Dispose();
        logger.RawCommands.Clear();

        await SearchAsync(client, type, extra: "limit=3");

        var statements = VectorStatements(logger, out var texts);
        statements.Should().HaveCount(1, "ranking, the tenant filter and the visibility check are one statement");
        var values = statements[0].Select(p => p.Value?.ToString()).ToList();
        values.Should().Contain(StorageConstants.DefaultTenantId, "the statement names its tenant");
        values.Should().Contain(type).And.Contain(new AiOptions().EmbeddingModel);
        values.Should().Contain("3", "the limit is a parameter of the statement");
        // Marten numbers the placeholders, so the limit is the last parameter and not a literal.
        texts[0].Should().MatchRegex(@"ORDER BY \(e\.embedding OPERATOR\(public\.<=>\) CAST\(\$\d+ AS public\.vector\)\), e\.id LIMIT \$\d+\z",
            "the ordering by distance then id and the limit are in the statement, and the limit is a parameter");
        texts[0].Should().NotContain(type, "no request value is part of the text");
        texts[0].Should().NotContain("photovoltaic");

        logger.RawCommands.Should().NotContain(c => c.Sql.Contains("mt_doc_content_embeddings"),
            "the stored vectors are not read into the application");
        logger.RawCommands.Should().NotContain(c => c.Sql.Contains("set_config"), "no setting is sent before the statement");
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("sensitive")]
    [InlineData("retyped")]
    [InlineData("deleted")]
    public async Task An_entry_that_changed_after_indexing_is_not_returned_while_the_others_are(string change)
    {
        var (host, admin, logger) = await ReadyHostAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var type = NewType();
        var entries = await SeedAsync(store, StorageConstants.DefaultTenantId, type,
            ("solar", Words), ("solar-two", Words + " panels"));
        await IndexAsync(admin, type);

        // The baseline: both entries are hits before the change, so the exclusion below means something.
        var before = await SearchAsync(host.CreateClient(), type);
        before.Hits.Select(h => h.Slug).Should().BeEquivalentTo(["solar", "solar-two"], "both entries are live and indexed");

        await using (var session = store.LightweightSession())
        {
            var solar = await session.LoadAsync<Content>(entries[0].Id, Ct);
            switch (change)
            {
                case "draft": solar!.Status = ContentStatus.Draft; session.Store(solar); break;
                case "sensitive": solar!.Sensitivity = SensitivityLevel.Sensitive; session.Store(solar); break;
                case "retyped": solar!.ContentType = NewType("other"); session.Store(solar); break;
                default: session.Delete(solar!); break;
            }

            await session.SaveChangesAsync(Ct);
        }

        var client = host.CreateClient();
        (await client.GetAsync("/api/public/gate-warmup", Ct)).Dispose();
        logger.RawCommands.Clear();
        var result = await SearchAsync(client, type);

        result.Hits.Select(h => h.Slug).Should().Equal(["solar-two"], $"an entry that is {change} after indexing does not surface");
        VectorStatements(logger, out _).Should().HaveCount(1, "the check ran in the ranking statement and the table was used");
    }

    private static readonly (string Slug, string Body)[] ByDistance =
    [
        ("nearest", Words),
        ("second", Words + " panels"),
        ("third", "renewable wind turbine energy generation blades"),
    ];

    /// <summary>Makes the entry no longer visible without indexing it again, so its vector row stays where it was.</summary>
    private static async Task HideAsync(IDocumentStore store, Guid id, string change)
    {
        await using var session = store.LightweightSession();
        var entry = await session.LoadAsync<Content>(id, Ct);
        if (change == "unpublished")
        {
            entry!.Status = ContentStatus.Draft;
        }
        else
        {
            entry!.Sensitivity = SensitivityLevel.Sensitive;
        }

        session.Store(entry);
        await session.SaveChangesAsync(Ct);
    }

    [Theory]
    [InlineData("unpublished")]
    [InlineData("hidden")]
    public async Task An_entry_that_is_no_longer_visible_does_not_take_a_place_in_the_page(string change)
    {
        var (host, admin, _) = await ReadyHostAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var type = NewType();
        var entries = await SeedAsync(store, StorageConstants.DefaultTenantId, type, ByDistance);
        await IndexAsync(admin, type);

        var control = await SearchAsync(host.CreateClient(), type, extra: "limit=1");
        control.Hits.Select(h => h.Slug).Should().Equal(["nearest"], "before the change the nearest entry is the one hit");

        await HideAsync(store, entries[0].Id, change);

        var client = host.CreateClient();
        var result = await SearchAsync(client, type, extra: "limit=1");

        result.Hits.Select(h => h.Slug).Should().Equal(
            ["second"], $"the nearest entry is {change}, so the page of one is the next nearest, not an empty page");
    }

    [Theory]
    [InlineData("unpublished")]
    [InlineData("hidden")]
    public async Task The_ranking_never_returns_an_entry_that_is_not_visible_and_fills_the_page_without_it(string change)
    {
        var (host, admin, _) = await ReadyHostAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var type = NewType();
        var entries = await SeedAsync(store, StorageConstants.DefaultTenantId, type, ByDistance);
        await IndexAsync(admin, type);
        var vector = (await new FakeEmbeddingClient().EmbedAsync(Words, Ct))!;
        var sql = host.Services.GetRequiredService<VectorSearch>().ReadySql!;
        var model = new AiOptions().EmbeddingModel;

        await using (var before = store.LightweightSession(StorageConstants.DefaultTenantId))
        {
            var control = await VectorQuery.RankAsync(before, sql, type, model, vector, 1, null, Ct);
            control.Select(h => h.Id).Should().Equal([entries[0].Id], "before the change the nearest entry is the one ranked");
        }

        await HideAsync(store, entries[0].Id, change);

        await using var session = store.LightweightSession(StorageConstants.DefaultTenantId);
        var one = await VectorQuery.RankAsync(session, sql, type, model, vector, 1, null, Ct);
        var all = await VectorQuery.RankAsync(session, sql, type, model, vector, 10, null, Ct);

        one.Select(h => h.Id).Should().Equal([entries[1].Id], "the entry that is not visible takes no place in the page");
        all.Select(h => h.Id).Should().Equal([entries[1].Id, entries[2].Id], "it is not ranked at all, and the others keep their order");
    }

    [Fact]
    public async Task A_tenant_is_ranked_its_own_entries_and_never_another_tenants()
    {
        var (host, _, _) = await ReadyHostAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var type = NewType();
        var tenantA = "vt-a-" + Guid.NewGuid().ToString("n")[..8];
        var tenantB = "vt-b-" + Guid.NewGuid().ToString("n")[..8];
        var a = await SeedAsync(store, tenantA, type, ("a-solar", Words));
        var b = await SeedAsync(store, tenantB, type, ("b-solar", Words), ("b-solar-two", Words));
        await StoreEmbeddingDocumentAsync(store, tenantA, a[0]);
        foreach (var entry in b)
        {
            await StoreEmbeddingDocumentAsync(store, tenantB, entry);
        }

        // The start step copies what is stored, a tenant at a time.
        var search = await StartAsync(host.Services);
        search.State.Should().Be(VectorSearchState.Ready);
        var sql = search.ReadySql!;
        var query = (await new FakeEmbeddingClient().EmbedAsync(Words, Ct))!;
        var model = new AiOptions().EmbeddingModel;

        await using var sessionA = store.LightweightSession(tenantA);
        await using var sessionB = store.LightweightSession(tenantB);
        var hitsA = await VectorQuery.RankAsync(sessionA, sql, type, model, query, 10, null, Ct);
        var hitsB = await VectorQuery.RankAsync(sessionB, sql, type, model, query, 10, null, Ct);

        hitsA.Select(h => h.Id).Should().BeEquivalentTo(a.Select(e => e.Id));
        hitsB.Select(h => h.Id).Should().BeEquivalentTo(b.Select(e => e.Id));
        (await RowsAsync(factory.ConnectionString, tenantA)).Should().Be(1);
        (await RowsAsync(factory.ConnectionString, tenantB)).Should().Be(2);
    }

    [Fact]
    public async Task A_filter_narrows_the_ranking_to_the_entries_it_matches()
    {
        var (host, admin, _) = await ReadyHostAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var type = NewType();
        await using (var session = store.LightweightSession())
        {
            session.Store(Definition(type));
            session.Store(Entry(type, "sports-1", Words, category: "sports"));
            session.Store(Entry(type, "news-1", Words, category: "news"));
            await session.SaveChangesAsync(Ct);
        }

        await IndexAsync(admin, type);
        var client = host.CreateClient();

        (await SearchAsync(client, type)).Hits.Should().HaveCount(2);
        (await SearchAsync(client, type, extra: "limit=10&filter[Category][eq]=news")).Hits.Select(h => h.Slug)
            .Should().Equal("news-1");
        (await SearchAsync(client, type, extra: "limit=10&filter[Category][eq]=weather")).Hits.Should().BeEmpty();
    }

    [Fact]
    public async Task A_query_vector_of_another_length_than_the_table_is_ranked_in_the_application_as_before()
    {
        await FreshAsync(factory.ConnectionString);
        var logger = new CapturingMartenLogger();
        var host = Host(factory, logger, o => o.EmbeddingDimensions = 64);
        var search = await StartAsync(host.Services);
        search.State.Should().Be(VectorSearchState.Ready);
        var type = NewType();
        await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);
        await IndexAsync(await AdminClientAsync(host, factory), type);
        var client = host.CreateClient();
        (await client.GetAsync("/api/public/gate-warmup", Ct)).Dispose();
        logger.RawCommands.Clear();

        var result = await SearchAsync(client, type);

        result.Hits.Select(h => h.Slug).Should().Equal(["solar", "wind"], "the embedder makes 128 values, the table holds 64, so the stored documents answer");
        logger.RawCommands.Should().NotContain(c => c.Sql.Contains("barako_ai_embedding_vectors_64"), "the table is not read for a vector it cannot hold");
    }

    [Fact]
    public async Task A_vector_of_another_length_than_the_table_is_stored_as_a_document_and_not_as_a_row()
    {
        await FreshAsync(factory.ConnectionString);
        var host = Host(factory, null, o => o.EmbeddingDimensions = 64);
        await StartAsync(host.Services);
        var type = NewType();
        await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);
        var admin = await AdminClientAsync(host, factory);

        var response = await admin.PostAsync($"/api/ai/index/{type}", null, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("indexed").GetInt32().Should().Be(Entries.Length);
        body.GetProperty("skipped").GetInt32().Should().Be(0);
        await using var session = host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await session.Query<ContentEmbedding>().CountAsync(e => e.ContentType == type, Ct)).Should().Be(Entries.Length,
            "the document is stored as it was before the table existed");
        (await ScalarAsync<long>(factory.ConnectionString,
            $"select count(*) from public.barako_ai_embedding_vectors_64 where content_type = '{type}'")).Should().Be(0);
    }

    [Fact]
    public async Task A_host_on_the_default_dimension_whose_model_makes_another_length_answers_and_indexes_as_before()
    {
        // The upgrade case: the default is 768, the model makes 128. Nothing the operator did changed, so nothing may break.
        await FreshAsync(factory.ConnectionString);
        var upgraded = Host(factory, null, o => o.EmbeddingDimensions = 768);
        var before = Host(factory);
        var search = await StartAsync(upgraded.Services);
        search.State.Should().Be(VectorSearchState.Ready, "the empty 768 table is made, and it holds nothing of this model");
        var type = NewType();
        await SeedAsync(upgraded.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);

        (await SearchAsync(upgraded.CreateClient(), type)).Hits.Should().BeEmpty("a type nobody indexed answers 200 and empty, as before");
        await IndexAsync(await AdminClientAsync(upgraded, factory), type);

        var after = await SearchAsync(upgraded.CreateClient(), type);
        var expected = await SearchAsync(before.CreateClient(), type);
        after.Hits.Should().NotBeEmpty();
        after.Hits.Select(h => h.Slug).Should().Equal(expected.Hits.Select(h => h.Slug), "the same answer a host that never had the table gives");
        await using var session = upgraded.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await session.Query<ContentEmbedding>().CountAsync(e => e.ContentType == type, Ct)).Should().Be(Entries.Length);
    }

    [Fact]
    public async Task A_search_holds_one_connection_at_a_time_the_ranking_transaction_is_over_before_the_reads()
    {
        var logger = new CapturingMartenLogger();
        var (host, admin, _) = await ReadyHostAsync();
        var probed = Host(factory, logger);
        await StartAsync(probed.Services);
        var type = NewType();
        await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);
        await IndexAsync(admin, type);
        var client = probed.CreateClient();
        (await client.GetAsync("/api/public/gate-warmup", Ct)).Dispose();

        // When the entries are read for the answer, no connection may still sit open in the ranking's transaction.
        var open = new List<long>();
        var reads = 0;
        logger.BeforeExecute = text =>
        {
            if (!text.Contains("mt_doc_contents") || text.Contains("barako_ai_embedding_vectors"))
            {
                return;
            }

            reads++;
            using var connection = new NpgsqlConnection(factory.ConnectionString);
            connection.Open();
            using var command = new NpgsqlCommand(
                "select count(*) from pg_stat_activity where state like 'idle in transaction%' and query like '%barako_ai_embedding_vectors%'", connection);
            open.Add((long)command.ExecuteScalar()!);
        };

        await SearchAsync(client, type);

        reads.Should().BeGreaterThan(0, "the entries are read after the ranking, which is the moment looked at");
        open.Should().OnlyContain(n => n == 0, "the ranking session was disposed, so its connection was returned before this read");
    }

    [Fact]
    public async Task An_index_built_with_another_model_answers_409_until_the_type_is_indexed_again()
    {
        var (first, admin, _) = await ReadyHostAsync(o => o.EmbeddingModel = "model-one");
        var type = NewType();
        await SeedAsync(first.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);
        await IndexAsync(admin, type);

        var second = Host(factory, null, o => o.EmbeddingModel = "model-two");
        await StartAsync(second.Services);
        var stale = await second.CreateClient().GetAsync($"/api/public/{type}/semantic?q={Uri.EscapeDataString(Words)}", Ct);

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict, "the vectors were made by another model");
        (await stale.Content.ReadAsStringAsync(Ct)).Should().Contain("reindex");

        await IndexAsync(await AdminClientAsync(second, factory), type);
        (await SearchAsync(second.CreateClient(), type)).Hits.Select(h => h.Slug).Should().Contain("solar");
    }

    [Fact]
    public async Task A_type_that_was_never_indexed_answers_with_no_results_and_not_409()
    {
        var (host, _, _) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);

        (await SearchAsync(host.CreateClient(), type)).Hits.Should().BeEmpty();
    }

    [Fact]
    public async Task Indexing_writes_the_embedding_document_and_the_table_row_in_the_same_save()
    {
        var (host, admin, logger) = await ReadyHostAsync();
        var type = NewType();
        var entries = await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);
        logger.RawCommands.Clear();

        await IndexAsync(admin, type);

        var rows = await ScalarAsync<long>(factory.ConnectionString,
            $"select count(*) from public.barako_ai_embedding_vectors_128 where content_type = '{type}'");
        rows.Should().Be(entries.Count);
        await using var session = host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await session.Query<ContentEmbedding>().CountAsync(e => e.ContentType == type, Ct)).Should().Be(entries.Count,
            "the document stays, so a host that drops the table loses nothing");
        // One batch is one transaction, so the document upserts and the row writes are in one save.
        var batches = logger.RawCommands.Where(c => c.Sql.Contains("barako_ai_embedding_vectors_128") && c.Sql.Contains("ON CONFLICT")).ToList();
        batches.Should().HaveCount(entries.Count);
    }

    [Fact]
    public async Task Entries_at_the_same_distance_come_back_in_id_order_on_every_run()
    {
        var (host, admin, _) = await ReadyHostAsync();
        var type = NewType();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var twins = await SeedAsync(
            store, StorageConstants.DefaultTenantId, type,
            Enumerable.Range(0, 6).Select(i => ($"twin-{i}", Words)).Append(("coffee", "espresso beans roast grinder barista")).ToArray());
        await IndexAsync(admin, type);
        var vector = (await new FakeEmbeddingClient().EmbedAsync(Words, Ct))!;
        var expected = twins.Where(t => t.Data["Slug"].ToString()!.StartsWith("twin-"))
            .Select(t => t.Id).OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ToList();

        for (var run = 0; run < 2; run++)
        {
            await using var session = store.LightweightSession(StorageConstants.DefaultTenantId);
            var hits = await VectorQuery.RankAsync(session, host.Services.GetRequiredService<VectorSearch>().ReadySql!, type, new AiOptions().EmbeddingModel, vector, 10, null, Ct);

            hits.Take(6).Select(h => h.Id).Should().Equal(expected, "six rows at one distance come back in id order");
            hits.Take(6).Select(h => h.Distance).Distinct().Should().HaveCount(1, "they really are at the same distance");
        }
    }

    [Fact]
    public async Task Indexing_a_type_again_replaces_the_row_and_does_not_add_one()
    {
        var (host, admin, _) = await ReadyHostAsync();
        var type = NewType();
        var entries = await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);

        await IndexAsync(admin, type);
        await IndexAsync(admin, type);

        (await ScalarAsync<long>(factory.ConnectionString,
            $"select count(*) from public.barako_ai_embedding_vectors_128 where content_type = '{type}'")).Should().Be(entries.Count);
    }
}
