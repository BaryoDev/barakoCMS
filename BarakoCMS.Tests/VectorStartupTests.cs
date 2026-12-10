using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.AI;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// The AI module's start step (#621): it makes the table and copies what is stored, once, in the
/// background, and a host without pgvector boots and keeps answering from the application.
/// </summary>
[Collection("Integration2")]
public class VectorStartupTests(IntegrationTestFixture factory)
{
    private const string Table = "public.barako_ai_embedding_vectors_128";

    private string Connection => factory.ConnectionString;

    [Fact]
    public async Task A_host_with_no_extension_starts_creates_nothing_and_answers_from_the_application()
    {
        await DropExtensionAsync(Connection);
        try
        {
            var host = Host(factory);
            var search = await StartAsync(host.Services);

            search.State.Should().Be(VectorSearchState.Unavailable);
            search.ReadySql.Should().BeNull();
            (await ScalarAsync<string>(Connection, "select extname from pg_extension where extname = 'vector'")).Should().BeNull(
                "the start step never issues CREATE EXTENSION");
            (await ScalarAsync<long>(Connection, "select count(*) from pg_tables where tablename like 'barako\\_ai\\_embedding\\_vectors\\_%'"))
                .Should().Be(0, "no table is made where the type it needs does not exist");

            // The same host answers a search from the stored vectors, as it did before pgvector.
            var type = NewType();
            var store = host.Services.GetRequiredService<IDocumentStore>();
            var entries = await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("solar", Words), ("coffee", "espresso beans roast grinder barista"));
            foreach (var entry in entries)
            {
                await StoreEmbeddingDocumentAsync(store, StorageConstants.DefaultTenantId, entry);
            }

            var response = await host.CreateClient().GetAsync($"/api/public/{type}/semantic?q={Uri.EscapeDataString(Words)}", Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, "a missing extension is not a 404");
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            body.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("slug").GetString()).Should().Equal("solar");
        }
        finally
        {
            await FreshAsync(Connection);
        }
    }

    [Fact]
    public async Task Indexing_without_the_extension_writes_the_embedding_documents_only()
    {
        await DropExtensionAsync(Connection);
        try
        {
            var host = Host(factory);
            await StartAsync(host.Services);
            var type = NewType();
            await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, ("solar", Words));

            var response = await (await AdminClientAsync(host, factory)).PostAsync($"/api/ai/index/{type}", null, Ct);

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            await using var session = host.Services.GetRequiredService<IDocumentStore>().QuerySession();
            (await session.Query<ContentEmbedding>().CountAsync(e => e.ContentType == type, Ct)).Should().Be(1);
        }
        finally
        {
            await FreshAsync(Connection);
        }
    }

    [Fact]
    public async Task The_start_step_makes_the_table_its_indexes_and_is_safe_to_run_again()
    {
        await FreshAsync(Connection);
        var host = Host(factory);

        var search = await StartAsync(host.Services);
        var again = await StartAsync(host.Services);

        search.State.Should().Be(VectorSearchState.Ready);
        again.State.Should().Be(VectorSearchState.Ready);
        // Read from the catalog, because to_regclass leaves the schema off when it is on the search path.
        (await ScalarAsync<string>(Connection,
            "select schemaname || '.' || tablename from pg_tables where tablename = 'barako_ai_embedding_vectors_128'")).Should().Be(Table);
        (await ScalarAsync<int>(Connection, "select a.atttypmod from pg_attribute a where a.attrelid = to_regclass('" + Table + "') and a.attname = 'embedding'"))
            .Should().Be(Dimensions);
        (await ScalarAsync<bool>(Connection,
            "select i.indisvalid from pg_index i join pg_class c on c.oid = i.indexrelid where c.relname = 'barako_ai_embedding_vectors_128_embedding_hnsw'"))
            .Should().BeTrue("the HNSW index is built and valid");
        (await ScalarAsync<string>(Connection,
            "select indexdef from pg_indexes where indexname = 'barako_ai_embedding_vectors_128_embedding_hnsw'"))
            .Should().Contain("USING hnsw").And.Contain("vector_cosine_ops");
        (await ScalarAsync<long>(Connection, "select count(*) from pg_indexes where tablename = 'barako_ai_embedding_vectors_128'"))
            .Should().Be(3, "the primary key, the tenant and type index, and the HNSW index, none of them twice");
    }

    [Fact]
    public async Task An_index_a_build_left_invalid_is_dropped_and_built_again()
    {
        await FreshAsync(Connection);
        var host = Host(factory);
        await StartAsync(host.Services);
        await ExecuteAsync(Connection,
            "update pg_index set indisvalid = false where indexrelid = 'public.barako_ai_embedding_vectors_128_embedding_hnsw'::regclass");

        await StartAsync(host.Services);

        (await ScalarAsync<bool>(Connection,
            "select i.indisvalid from pg_index i join pg_class c on c.oid = i.indexrelid where c.relname = 'barako_ai_embedding_vectors_128_embedding_hnsw'"))
            .Should().BeTrue();
    }

    [Fact]
    public async Task A_start_waits_while_another_node_holds_the_lock_and_then_does_the_work()
    {
        await FreshAsync(Connection);
        var host = Host(factory);
        await using var holder = new NpgsqlConnection(Connection);
        await holder.OpenAsync(Ct);
        await using (var take = new NpgsqlCommand($"select pg_advisory_lock({VectorStartup.LockKey})", holder))
        {
            await take.ExecuteScalarAsync(Ct);
        }

        var startup = host.Services.GetRequiredService<VectorStartup>();
        startup.LockRetry = TimeSpan.FromMilliseconds(50);
        var run = startup.RunAsync(Ct);

        var finishedEarly = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(1), Ct)) == run;
        finishedEarly.Should().BeFalse("another node holds the lock, so this one waits and builds nothing");
        (await ScalarAsync<string>(Connection, $"select to_regclass('{Table}')::text")).Should().BeNull();

        await using (var release = new NpgsqlCommand($"select pg_advisory_unlock({VectorStartup.LockKey})", holder))
        {
            await release.ExecuteScalarAsync(Ct);
        }

        await run.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        host.Services.GetRequiredService<VectorSearch>().State.Should().Be(VectorSearchState.Ready);
    }

    [Fact]
    public async Task Two_starts_at_once_both_finish_and_leave_one_table()
    {
        await FreshAsync(Connection);
        var one = Host(factory);
        var two = Host(factory);

        await Task.WhenAll(StartAsync(one.Services), StartAsync(two.Services));

        one.Services.GetRequiredService<VectorSearch>().State.Should().Be(VectorSearchState.Ready);
        two.Services.GetRequiredService<VectorSearch>().State.Should().Be(VectorSearchState.Ready);
        (await ScalarAsync<long>(Connection, "select count(*) from pg_tables where tablename like 'barako\\_ai\\_embedding\\_vectors\\_%'"))
            .Should().Be(1);
    }

    [Fact]
    public async Task A_table_with_a_column_of_another_length_is_left_alone_and_search_stays_in_the_application()
    {
        await FreshAsync(Connection);
        await ExecuteAsync(Connection,
            "create table public.barako_ai_embedding_vectors_128 (tenant_id varchar not null, id uuid not null, content_type varchar not null, "
            + "model varchar not null, embedding public.vector(64) not null, updated_at timestamptz not null, primary key (tenant_id, id))");
        var host = Host(factory);

        var search = await StartAsync(host.Services);

        search.State.Should().Be(VectorSearchState.DimensionMismatch);
        search.ReadySql.Should().BeNull();
        search.WritableSql.Should().BeNull("nothing is written to a table of the wrong length");
        (await ScalarAsync<int>(Connection, "select a.atttypmod from pg_attribute a where a.attrelid = to_regclass('" + Table + "') and a.attname = 'embedding'"))
            .Should().Be(64, "the table is not altered");

        var type = NewType();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var entries = await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("solar", Words));
        await StoreEmbeddingDocumentAsync(store, StorageConstants.DefaultTenantId, entries[0]);
        var response = await host.CreateClient().GetAsync($"/api/public/{type}/semantic?q={Uri.EscapeDataString(Words)}", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("\"solar\"");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(2001)]
    public void A_dimension_outside_one_to_two_thousand_is_refused_when_the_options_are_read(int dimensions)
    {
        var host = Host(factory, null, o => o.EmbeddingDimensions = dimensions);

        var read = () => host.Services.GetRequiredService<IOptions<AiOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().WithMessage("*EmbeddingDimensions*");
    }

    [Fact]
    public void The_dimension_is_768_unless_it_is_set()
    {
        new AiOptions().EmbeddingDimensions.Should().Be(768);
        AiOptions.MaxEmbeddingDimensions.Should().Be(2000);
    }

    [Fact]
    public async Task The_module_off_means_the_hosted_service_does_nothing()
    {
        await FreshAsync(Connection);
        var host = Host(factory);
        await host.Services.GetRequiredService<IEnumerable<Microsoft.Extensions.Hosting.IHostedService>>()
            .OfType<VectorStartService>().Single().StartAsync(Ct);

        host.Services.GetRequiredService<VectorSearch>().State.Should().Be(VectorSearchState.NotStarted);
        (await ScalarAsync<long>(Connection, "select count(*) from pg_tables where tablename like 'barako\\_ai\\_embedding\\_vectors\\_%'"))
            .Should().Be(0);
    }

    [Fact]
    public async Task The_module_on_runs_the_step_after_the_host_is_up_and_the_host_does_not_wait_for_it()
    {
        await FreshAsync(Connection);
        var host = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.PostConfigure<AiOptions>(o =>
            {
                o.Enabled = true;
                o.EmbeddingDimensions = Dimensions;
            })));

        // Creating the client starts the host, which starts the hosted service.
        using var client = host.CreateClient();
        var search = host.Services.GetRequiredService<VectorSearch>();

        await search.Settled.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        search.State.Should().Be(VectorSearchState.Ready);
        (await client.GetAsync("/health", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task With_the_extension_in_schema_extensions_the_table_ranks_and_the_column_is_typed_from_that_schema()
    {
        // Where the owner job puts it (#1564): a schema the app role can use and not write to, and not on its search path.
        await DropExtensionAsync(Connection);
        await ExecuteAsync(Connection, "CREATE SCHEMA IF NOT EXISTS extensions; CREATE EXTENSION vector SCHEMA extensions");
        try
        {
            var host = Host(factory);
            var search = await StartAsync(host.Services);

            search.State.Should().Be(VectorSearchState.Ready);
            search.ReadySql!.CreateTable.Should().Contain("extensions.vector(128)");
            search.ReadySql.Search(false).Should().Contain("OPERATOR(extensions.<=>)");
            (await ScalarAsync<string>(Connection,
                "select format_type(a.atttypid, a.atttypmod) from pg_attribute a where a.attrelid = to_regclass('" + Table + "') and a.attname = 'embedding'"))
                .Should().Be("extensions.vector(128)");

            var type = NewType();
            await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, ("solar", Words), ("coffee", "espresso beans roast grinder barista"));
            var response = await (await AdminClientAsync(host, factory)).PostAsync($"/api/ai/index/{type}", null, Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));

            var found = await host.CreateClient().GetAsync($"/api/public/{type}/semantic?q={Uri.EscapeDataString(Words)}", Ct);
            found.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await found.Content.ReadFromJsonAsync<JsonElement>(Ct);
            body.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("slug").GetString()).Should().Equal("solar");
        }
        finally
        {
            await DropExtensionAsync(Connection);
            await ExecuteAsync(Connection, "DROP SCHEMA IF EXISTS extensions");
            await FreshAsync(Connection);
        }
    }

    // ---- backfill ----

    [Fact]
    public async Task The_stored_embeddings_are_copied_in_batches_for_every_tenant_and_the_odd_lengths_are_counted()
    {
        await FreshAsync(Connection);
        var host = Host(factory);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenantA = "vb-a-" + Guid.NewGuid().ToString("n")[..8];
        var tenantB = "vb-b-" + Guid.NewGuid().ToString("n")[..8];
        var typeA = NewType("a");
        var typeB = NewType("b");
        var a = await SeedAsync(store, tenantA, typeA, Enumerable.Range(0, 7).Select(i => ($"a-{i}", $"{Words} number{i}")).ToArray());
        var b = await SeedAsync(store, tenantB, typeB, ("b-0", Words), ("b-1", "espresso beans roast"));
        foreach (var entry in a)
        {
            await StoreEmbeddingDocumentAsync(store, tenantA, entry);
        }

        foreach (var entry in b)
        {
            await StoreEmbeddingDocumentAsync(store, tenantB, entry);
        }

        // Two embeddings of another length, one from a model that made shorter vectors.
        // A type of its own: a content type name is unique within a tenant.
        var odd = await SeedAsync(store, tenantB, NewType("odd"), ("odd-0", "odd"), ("odd-1", "odder"));
        await StoreEmbeddingDocumentAsync(store, tenantB, odd[0], new float[10]);
        await StoreEmbeddingDocumentAsync(store, tenantB, odd[1], new float[300]);

        var search = await StartAsync(host.Services, batchSize: 3);

        search.State.Should().Be(VectorSearchState.Ready);
        (await RowsAsync(Connection, tenantA)).Should().Be(7);
        (await RowsAsync(Connection, tenantB)).Should().Be(2);
        search.Backfill.OtherLength.Should().BeGreaterThanOrEqualTo(2);
        search.Backfill.Converted.Should().BeGreaterThanOrEqualTo(9);
        search.Backfill.Batches.Should().BeGreaterThanOrEqualTo(4, "seven embeddings in batches of three, and two more, take more than three statements");

        var again = await StartAsync(host.Services, batchSize: 3);
        again.Backfill.Converted.Should().Be(0, "a row that is there is kept as it is");
        (await RowsAsync(Connection, tenantA)).Should().Be(7);
    }

    [Fact]
    public async Task A_batch_of_other_length_embeddings_does_not_stall_the_copy()
    {
        await FreshAsync(Connection);
        var host = Host(factory);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = "vs-" + Guid.NewGuid().ToString("n")[..8];
        var type = NewType();
        var entries = await SeedAsync(store, tenant, type, Enumerable.Range(0, 9).Select(i => ($"s-{i}", $"{Words} number{i}")).ToArray());
        // The first six by id hold a short vector, so whole batches of three have nothing to copy.
        // Postgres orders a uuid by its bytes, which is the order of its text, and not the order .NET gives a Guid.
        var ordered = entries.OrderBy(e => e.Id.ToString("D"), StringComparer.Ordinal).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            await StoreEmbeddingDocumentAsync(store, tenant, ordered[i], i < 6 ? new float[5] : null);
        }

        var search = await StartAsync(host.Services, batchSize: 3);

        (await RowsAsync(Connection, tenant)).Should().Be(3, "the cursor moves past rows of another length");
        search.Backfill.OtherLength.Should().BeGreaterThanOrEqualTo(6);
    }

    [Fact]
    public async Task A_row_older_than_its_document_is_replaced_by_the_copy()
    {
        await FreshAsync(Connection);
        var host = Host(factory);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = "vr-" + Guid.NewGuid().ToString("n")[..8];
        var entries = await SeedAsync(store, tenant, NewType(), ("solar", Words));
        await StoreEmbeddingDocumentAsync(store, tenant, entries[0], updatedAt: DateTime.UtcNow.AddMinutes(-10));
        await StartAsync(host.Services);
        var changed = new float[Dimensions];
        changed[0] = 7;

        // Indexed again on a node that was not writing rows: only the document changed.
        await StoreEmbeddingDocumentAsync(store, tenant, entries[0], changed, DateTime.UtcNow);
        var search = await StartAsync(host.Services);

        search.Backfill.Converted.Should().BeGreaterThanOrEqualTo(1);
        (await ScalarAsync<float>(Connection, $"select (embedding::real[])[1] from {Table} where tenant_id = '{tenant}'")).Should().Be(7f,
            "the document is newer than the row, so the row takes its vector");
    }

    [Fact]
    public async Task A_row_written_by_indexing_is_not_overwritten_by_a_later_copy_of_the_old_document()
    {
        await FreshAsync(Connection);
        var host = Host(factory);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = "vw-" + Guid.NewGuid().ToString("n")[..8];
        var type = NewType();
        var entries = await SeedAsync(store, tenant, type, ("solar", Words));
        await StoreEmbeddingDocumentAsync(store, tenant, entries[0]);
        await StartAsync(host.Services);
        var fresh = new float[Dimensions];
        fresh[0] = 1;
        await using (var session = store.LightweightSession(tenant))
        {
            VectorQuery.QueueWrite(session, host.Services.GetRequiredService<VectorSearch>().ReadySql!, entries[0].Id, type, "m", fresh);
            await session.SaveChangesAsync(Ct);
        }

        await StartAsync(host.Services);

        (await ScalarAsync<string>(Connection, $"select model from {Table} where id = '{entries[0].Id}'")).Should().Be("m");
    }
}
