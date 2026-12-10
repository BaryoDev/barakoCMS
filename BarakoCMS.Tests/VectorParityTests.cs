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
/// The ranking in the database is the ranking the application would make: the same ids in the same order as
/// <see cref="Vectors.Cosine"/>, entries at the same distance in id order, over a type with more embeddings than
/// the scan limit of the in-memory path (#621).
/// </summary>
[Collection("Integration2")]
public class VectorParityTests(IntegrationTestFixture factory)
{
    private const int Dims = 32;
    private const int Entries = 2000;
    private const int MainEntries = 1500;
    private const int OtherTypes = 4;
    private const int TieEvery = 50;

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    private static float[] Around(float[] center, Random random) =>
        center.Select(c => c + (float)(Gaussian(random) * 0.5)).ToArray();

    [Fact]
    public async Task The_database_returns_the_ids_the_application_would_in_the_same_order_over_more_rows_than_the_scan_limit()
    {
        MainEntries.Should().BeGreaterThan(AiOptions.DefaultSemanticSearchScanLimit, "the in-memory path would have stopped reading before the end");
        await FreshAsync(factory.ConnectionString);
        var host = Host(factory, null, o => o.EmbeddingDimensions = Dims);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var random = new Random(7);
        var center = Enumerable.Range(0, Dims).Select(_ => (float)Gaussian(random)).ToArray();
        var prefix = NewType("pr");
        var main = $"{prefix}-main";
        var stored = new List<(Guid Id, float[] Vector)>();

        for (var chunk = 0; chunk < Entries; chunk += 500)
        {
            await using var session = store.LightweightSession();
            for (var i = chunk; i < chunk + 500; i++)
            {
                var type = i < MainEntries ? main : $"{prefix}-{i % OtherTypes}";
                var content = Entry(type, $"e-{i}", "parity");
                // Every so often an entry has exactly the vector of the one before it, so two rows tie.
                var vector = i % TieEvery == 1 && i < MainEntries ? stored[^1].Vector : Around(center, random);
                if (i < MainEntries)
                {
                    stored.Add((content.Id, vector));
                }

                session.Store(content);
                session.Store(new ContentEmbedding { Id = content.Id, ContentType = type, Slug = $"e-{i}", Title = $"e-{i}", Vector = vector });
            }

            await session.SaveChangesAsync(Ct);
        }

        var search = await StartAsync(host.Services);
        search.State.Should().Be(VectorSearchState.Ready);
        var sql = search.ReadySql!;
        var model = new AiOptions().EmbeddingModel;

        var queries = new List<(float[] Vector, int Limit)>();
        for (var q = 0; q < 6; q++)
        {
            queries.Add((Around(center, random), q == 5 ? 60 : 10));
        }

        // A query that is an entry's own vector. Entry 51 has the vector of entry 50, so the top of the page is a tie.
        queries.Add((stored[TieEvery].Vector, 10));

        foreach (var (query, limit) in queries)
        {
            var expected = stored
                .Select(s => (s.Id, Distance: 1 - Vectors.Cosine(query, s.Vector)))
                .Where(s => s.Distance <= 0.6)
                .OrderBy(s => s.Distance).ThenBy(s => s.Id.ToString("D"), StringComparer.Ordinal)
                .Take(limit).ToList();

            await using var session = store.LightweightSession(StorageConstants.DefaultTenantId);
            var hits = await VectorQuery.RankAsync(session, sql, main, model, query, limit, null, Ct);

            hits.Should().HaveCount(limit, "the type has far more entries than the limit");
            hits.Select(h => h.Id).Should().Equal(expected.Select(e => e.Id), "the same ids in the same order as the application ranks them");
            hits.Select(h => h.Distance).Should().BeEquivalentTo(
                expected.Select(e => e.Distance), o => o.WithStrictOrdering().Using<double>(c => c.Subject.Should().BeApproximately(c.Expectation, 1e-5)).WhenTypeIs<double>());
        }
    }
}
