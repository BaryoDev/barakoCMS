using System.Net.Http.Headers;
using BarakoCMS.AI;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BarakoCMS.Tests;

/// <summary>What the vector tests share: the extension and the tables as the tests find them, hosts, and seeded entries.</summary>
internal static class VectorTestSupport
{
    public const int Dimensions = 128;

    public const string Words = "photovoltaic renewable sunlight energy generation";

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    public static async Task<T?> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync(Ct);
        return value is null or DBNull ? default : (T)value;
    }

    /// <summary>
    /// Holds the transaction advisory lock named <paramref name="key"/> from a connection of its own, so code that takes
    /// the same lock has to wait. Dispose it to release the lock.
    /// </summary>
    public static async Task<IAsyncDisposable> HoldAdvisoryLockAsync(string connectionString, string key)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand("select pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction))
        {
            command.Parameters.AddWithValue("key", key);
            await command.ExecuteNonQueryAsync(Ct);
        }

        return new HeldLock(connection, transaction);
    }

    private sealed class HeldLock(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.RollbackAsync(Ct);
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    /// <summary>Drops every vectors table, so the extension can be dropped and a test starts from none.</summary>
    public static async Task DropVectorTablesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            "select schemaname || '.' || tablename from pg_tables where tablename like 'barako\\_ai\\_embedding\\_vectors\\_%'", connection))
        await using (var reader = await list.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in tables)
        {
            await using var drop = new NpgsqlCommand($"drop table if exists {table}", connection);
            await drop.ExecuteNonQueryAsync(Ct);
        }
    }

    public static async Task DropExtensionAsync(string connectionString)
    {
        await DropVectorTablesAsync(connectionString);
        await ExecuteAsync(connectionString, "DROP EXTENSION IF EXISTS vector");
    }

    /// <summary>pgvector in schema public, and no vectors table: the state of a host that has the extension and has not started the module.</summary>
    public static async Task FreshAsync(string connectionString)
    {
        await DropVectorTablesAsync(connectionString);
        await ExecuteAsync(connectionString, "CREATE EXTENSION IF NOT EXISTS vector SCHEMA public");
    }

    /// <summary>A host whose embeddings are <see cref="Dimensions"/> long, with the module's start step left for the test to run.</summary>
    public static WebApplicationFactory<Program> Host(
        IntegrationTestFixture factory, CapturingMartenLogger? logger = null, Action<AiOptions>? configure = null) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            if (logger is not null)
            {
                services.ConfigureMarten(options => options.Logger(logger));
            }

            services.PostConfigure<AiOptions>(o =>
            {
                o.EmbeddingDimensions = Dimensions;
                configure?.Invoke(o);
            });
        }));

    /// <summary>Runs the start step the way the hosted service does, once, and waits for it.</summary>
    public static async Task<VectorSearch> StartAsync(IServiceProvider services, int? batchSize = null)
    {
        var startup = services.GetRequiredService<VectorStartup>();
        if (batchSize is { } size)
        {
            startup.BatchSize = size;
        }

        startup.LockRetry = TimeSpan.FromMilliseconds(100);
        await startup.RunAsync(Ct);
        var search = services.GetRequiredService<VectorSearch>();
        await search.Settled.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        return search;
    }

    public static async Task<HttpClient> AdminClientAsync(WebApplicationFactory<Program> host, IntegrationTestFixture factory)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.StoredUserTokenAsync("SuperAdmin"));
        return client;
    }

    public static ContentTypeDefinition Definition(string type) => new()
    {
        Id = Guid.NewGuid(),
        Name = type,
        DisplayName = type,
        IsPubliclyDeliverable = true,
        Fields =
        [
            new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string", Sensitivity = SensitivityLevel.Public },
            new FieldDefinition { Name = "Slug", DisplayName = "Slug", Type = "slug", Sensitivity = SensitivityLevel.Public },
            new FieldDefinition { Name = "Category", DisplayName = "Category", Type = "string", Sensitivity = SensitivityLevel.Public },
            new FieldDefinition { Name = "Body", DisplayName = "Body", Type = "markdown", Sensitivity = SensitivityLevel.Public },
        ],
    };

    public static Content Entry(
        string type, string slug, string body, ContentStatus status = ContentStatus.Published,
        SensitivityLevel sensitivity = SensitivityLevel.Public, string category = "news") => new()
    {
        Id = Guid.NewGuid(),
        ContentType = type,
        Status = status,
        Sensitivity = sensitivity,
        Data = new Dictionary<string, object> { ["Title"] = slug, ["Slug"] = slug, ["Category"] = category, ["Body"] = body },
    };

    /// <summary>The type and its entries stored for one tenant, with no vectors yet. Returns the entries.</summary>
    public static async Task<List<Content>> SeedAsync(
        IDocumentStore store, string tenant, string type, params (string Slug, string Body)[] entries)
    {
        await using var session = store.LightweightSession(tenant);
        session.Store(Definition(type));
        var stored = entries.Select(e => Entry(type, e.Slug, e.Body)).ToList();
        foreach (var entry in stored)
        {
            session.Store(entry);
        }

        await session.SaveChangesAsync(Ct);
        return stored;
    }

    /// <summary>A stored embedding document for an entry, as the index endpoint wrote it before this table existed.</summary>
    public static async Task StoreEmbeddingDocumentAsync(
        IDocumentStore store, string tenant, Content entry, float[]? vector = null, DateTime? updatedAt = null)
    {
        vector ??= (await new FakeEmbeddingClient().EmbedAsync(entry.Data["Body"].ToString()!, Ct))!;
        await using var session = store.LightweightSession(tenant);
        session.Store(new ContentEmbedding
        {
            Id = entry.Id,
            ContentType = entry.ContentType,
            Slug = entry.Data["Slug"].ToString(),
            Title = entry.Data["Title"].ToString(),
            Vector = vector,
            UpdatedAt = updatedAt ?? DateTime.UtcNow,
        });
        await session.SaveChangesAsync(Ct);
    }

    public static string NewType(string prefix = "vec") => prefix + "-" + Guid.NewGuid().ToString("n")[..8];

    public static Task<long> RowsAsync(string connectionString, string tenant, string table = "public.barako_ai_embedding_vectors_128") =>
        ScalarAsync<long>(connectionString, $"select count(*) from {table} where tenant_id = '{tenant}'");
}
