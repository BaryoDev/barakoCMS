using BarakoCMS.AI;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// The approximate index finds nearly what an exact scan would, also when the type is a tenth of the
/// table, which is the case the iterative scan setting is for (#621).
/// </summary>
[Collection("Integration2")]
public class VectorRecallTests(IntegrationTestFixture factory)
{
    private const int Dims = 32;
    private const int Entries = 2000;
    private const int Types = 10;
    private const int Queries = 20;
    private const int Limit = 10;

    private static float[] Around(float[] center, Random random) =>
        center.Select(c => c + (float)(Gaussian(random) * 0.1)).ToArray();

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    private static double Distance(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return 1 - dot / Math.Sqrt(na * nb);
    }

    [Fact]
    public async Task Ranking_a_type_that_is_a_tenth_of_the_table_returns_a_full_page_with_recall_of_at_least_90_percent()
    {
        await FreshAsync(factory.ConnectionString);
        var host = Host(factory, null, o => o.EmbeddingDimensions = Dims);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var random = new Random(7);
        var center = Enumerable.Range(0, Dims).Select(_ => (float)Gaussian(random)).ToArray();
        var prefix = NewType("rc");
        var vectors = new Dictionary<Guid, (string Type, float[] Vector)>();

        // One cluster, so the nearest neighbours of a query are spread over every type and a tenth of them match.
        for (var chunk = 0; chunk < Entries; chunk += 500)
        {
            await using var session = store.LightweightSession();
            for (var i = chunk; i < chunk + 500; i++)
            {
                var type = $"{prefix}-{i % Types}";
                var content = Entry(type, $"e-{i}", "recall");
                var vector = Around(center, random);
                vectors[content.Id] = (type, vector);
                session.Store(content);
                session.Store(new ContentEmbedding { Id = content.Id, ContentType = type, Slug = $"e-{i}", Title = $"e-{i}", Vector = vector });
            }

            await session.SaveChangesAsync(Ct);
        }

        var search = await StartAsync(host.Services);
        search.State.Should().Be(VectorSearchState.Ready);
        var sql = search.ReadySql!;
        // Only the HNSW index can serve the ordering once the others are out of the way, so the statement that runs is the one under test.
        await ExecuteAsync(factory.ConnectionString, $"drop index if exists public.{sql.TableName}_tenant_type_idx");
        var model = new AiOptions().EmbeddingModel;

        var found = 0;
        for (var q = 0; q < Queries; q++)
        {
            var type = $"{prefix}-{q % Types}";
            var query = Around(center, random);
            var exact = vectors.Where(v => v.Value.Type == type)
                .OrderBy(v => Distance(query, v.Value.Vector)).Take(Limit).Select(v => v.Key).ToHashSet();

            await using var session = store.LightweightSession(StorageConstants.DefaultTenantId);
            await session.BeginTransactionAsync(Ct);
            // THIS FORCES THE PLAN. Left to itself the planner serves this statement exactly (the btree and the
            // primary keys, then a sort), at every size measured up to 200000 rows, and the index is not read.
            // With sorting off as well only the ordered HNSW scan is left, which is the path the page limit and
            // the iterative scan setting are for. The plan is read back below, so the test cannot pass without the index.
            await session.QueryAsync<int>(
                "select count(*)::int from (select set_config('enable_seqscan', 'off', true), set_config('enable_bitmapscan', 'off', true), "
                + "set_config('enable_sort', 'off', true)) s", Ct);
            if (q == 0)
            {
                var plan = await session.AdvancedSql.QueryAsync<string>(
                    "EXPLAIN " + sql.Search(false), Ct, VectorQuery.SearchArguments(session.TenantId, type, model, query, Limit, null));
                var text = string.Join('\n', plan);
                text.Should().Contain(sql.HnswIndexName, "the forced plan reads the HNSW index, or this test says nothing about it");
            }

            var hits = await VectorQuery.RankAsync(session, sql, type, model, query, Limit, null, Ct);

            hits.Should().HaveCount(Limit, "the type has far more than ten entries and the index scan goes on until the limit is filled");
            found += hits.Count(h => exact.Contains(h.Id));
        }

        ((double)found / (Queries * Limit)).Should().BeGreaterThanOrEqualTo(0.9, "recall of the approximate index against an exact scan");
    }
}
