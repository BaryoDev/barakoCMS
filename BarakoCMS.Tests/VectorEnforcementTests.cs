using BarakoCMS.AI;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// On a database that enforces the tenant filter, the vectors table has the policy the document tables
/// have, and the start step, the copy and the search all run as the tenant (#621). The shared fixture
/// connects as a superuser, which row level security never binds, so this runs on a database of its own.
/// </summary>
[Collection("Integration2")]
public class VectorEnforcementTests(IntegrationTestFixture factory)
{
    private static async Task<string> RegisterAsync(IDocumentStore store, string prefix)
    {
        var slug = $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 9)];
        await using var session = store.LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    private async Task<WebApplication> BuildAsync()
    {
        var app = await EnforcedDatabaseHost.BuildAsync(
            factory.ConnectionString, Ct,
            modules =>
            {
                modules.Discover = false;
                modules.Add(new AiModule());
            },
            services => services.PostConfigure<AiOptions>(o => o.EmbeddingDimensions = Dimensions));

        // The role owns the database and is not a superuser, so the extension is put in by the superuser,
        // which is what the owner job does on a real deployment.
        var store = app.Services.GetRequiredService<IDocumentStore>();
        await using var probe = store.Storage.Database.CreateConnection();
        var database = probe.Database;
        var admin = new NpgsqlConnectionStringBuilder(factory.ConnectionString) { Database = database }.ConnectionString;
        await ExecuteAsync(admin, "CREATE EXTENSION IF NOT EXISTS vector SCHEMA public");
        return app;
    }

    [Fact]
    public async Task With_enforcement_on_each_tenant_ranks_and_counts_only_its_own_vectors()
    {
        var app = await BuildAsync();
        try
        {
            var store = app.Services.GetRequiredService<IDocumentStore>();
            var tenantA = await RegisterAsync(store, "rls-a");
            var tenantB = await RegisterAsync(store, "rls-b");
            var type = NewType();
            var a = await SeedAsync(store, tenantA, type, ("a-solar", Words));
            var b = await SeedAsync(store, tenantB, type, ("b-solar", Words), ("b-solar-two", Words));
            await StoreEmbeddingDocumentAsync(store, tenantA, a[0]);
            foreach (var entry in b)
            {
                await StoreEmbeddingDocumentAsync(store, tenantB, entry);
            }

            var search = await StartAsync(app.Services);

            search.State.Should().Be(VectorSearchState.Ready, "the app role can make the table and use the extension");
            var query = (await new FakeEmbeddingClient().EmbedAsync(Words, Ct))!;
            var model = new AiOptions().EmbeddingModel;
            await using (var sessionA = store.LightweightSession(tenantA))
            {
                var hits = await VectorQuery.RankAsync(sessionA, search.ReadySql!, type, model, query, 10, null, Ct);
                hits.Select(h => h.Id).Should().BeEquivalentTo(a.Select(e => e.Id));
            }

            await using (var sessionB = store.LightweightSession(tenantB))
            {
                var hits = await VectorQuery.RankAsync(sessionB, search.ReadySql!, type, model, query, 10, null, Ct);
                hits.Select(h => h.Id).Should().BeEquivalentTo(b.Select(e => e.Id));
            }

            // A statement that forgot its tenant would still see one tenant's rows only: the policy is on the table.
            await using var unfiltered = store.QuerySession(tenantA);
            var seen = await unfiltered.AdvancedSql.QueryAsync<long>(
                $"select count(*) from {search.ReadySql!.Table} where content_type = ?", Ct, type);
            seen.Single().Should().Be(1, "the database filters by tenant even when the statement does not");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_vectors_table_has_the_tenant_policy_and_forced_row_level_security_like_the_document_tables()
    {
        var app = await BuildAsync();
        try
        {
            var search = await StartAsync(app.Services);
            search.State.Should().Be(VectorSearchState.Ready);
            var store = app.Services.GetRequiredService<IDocumentStore>();
            await using var connection = store.Storage.Database.CreateConnection();
            await connection.OpenAsync(Ct);
            await using var policies = new NpgsqlCommand(
                "select tablename, qual from pg_policies where policyname = 'marten_tenant_isolation' and tablename in ('mt_doc_contents', 'barako_ai_embedding_vectors_128') order by 1", connection);
            await using var reader = await policies.ExecuteReaderAsync(Ct);
            var found = new Dictionary<string, string>();
            while (await reader.ReadAsync(Ct))
            {
                found[reader.GetString(0)] = reader.GetString(1);
            }

            found.Keys.Should().BeEquivalentTo("mt_doc_contents", "barako_ai_embedding_vectors_128");
            found["barako_ai_embedding_vectors_128"].Should().Be(found["mt_doc_contents"], "the policy is copied, not written again");
            await reader.CloseAsync();

            await using var forced = new NpgsqlCommand(
                "select relrowsecurity and relforcerowsecurity from pg_class where relname = 'barako_ai_embedding_vectors_128'", connection);
            (await forced.ExecuteScalarAsync(Ct)).Should().Be(true);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
