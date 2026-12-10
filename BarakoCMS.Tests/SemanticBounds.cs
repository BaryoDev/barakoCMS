using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.AI;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Site;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Serilog.Core;
using Serilog.Events;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// What the semantic search bound tests share: a host with pgvector ready and a fake embedder, a way to make a
/// ranking slow by holding a lock on a table it reads, a log sink that sees the endpoint's warnings, and search
/// calls that give each request an address of its own.
/// </summary>
internal sealed class SemanticBounds(IntegrationTestFixture factory)
{
    public const string VectorsTable = "public.barako_ai_embedding_vectors_128";

    public const string ContentTable = "public.mt_doc_contents";

    /// <summary>The query text the embedder holds until it is released.</summary>
    public const string HoldQuery = "hold photovoltaic renewable sunlight energy generation";

    public const string EndpointContext = "BarakoCMS.AI.Features.SemanticSearchEndpoint";

    public static readonly (string Slug, string Body)[] Entries =
    [
        ("solar", "photovoltaic renewable sunlight energy generation"),
        ("wind", "renewable wind turbine energy generation blades"),
        ("coffee", "espresso beans roast grinder barista"),
    ];

    public IntegrationTestFixture Factory => factory;

    /// <summary>
    /// The application name of every connection the hosts of this test open, so a count of statements in the
    /// database names this test's own and never one a host left over from another class is still running.
    /// </summary>
    public string AppName { get; } = "bnd-" + Guid.NewGuid().ToString("n")[..10];

    private string OwnConnection(string? baseString = null) => (baseString ?? factory.ConnectionString) + ";Application Name=" + AppName;

    /// <summary>A host with the module's start step left to the test, its connections named for this test.</summary>
    public WebApplicationFactory<Program> NotStartedHost(Action<AiOptions>? configure = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DATABASE_URL", OwnConnection());
            builder.ConfigureServices(services => services.PostConfigure<AiOptions>(o =>
            {
                o.EmbeddingDimensions = Dimensions;
                configure?.Invoke(o);
            }));
        });

    /// <summary>The fake embedder, counting its calls, and holding or failing the ones a test names.</summary>
    public sealed class CountingEmbedder : IEmbeddingClient
    {
        private readonly FakeEmbeddingClient _inner = new();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _entered = new(0);
        private int _calls;

        public string? HoldText { get; init; }

        public bool Configured { get; set; } = true;

        public bool IsConfigured => Configured;

        public int Calls => Volatile.Read(ref _calls);

        public void Release() => _release.TrySetResult();

        /// <summary>Returns once <paramref name="count"/> held calls are waiting at the embedder.</summary>
        public async Task WaitHeldAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                (await _entered.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Should().BeTrue($"held call {i + 1} of {count} reached the embedder");
            }
        }

        public async Task<float[]?> EmbedAsync(string text, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (text == HoldText)
            {
                _entered.Release();
                await _release.Task.WaitAsync(ct);
            }

            return await _inner.EmbedAsync(text, ct);
        }
    }

    /// <summary>
    /// Serilog owns logging in the host and reads sinks from the container, so a plain logger provider never sees
    /// a line. This keeps the warnings the endpoint wrote, as rendered text.
    /// </summary>
    public sealed class WarningSink : ILogEventSink
    {
        private readonly List<string> _lines = [];

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.Level == LogEventLevel.Warning
                && logEvent.Properties.TryGetValue("SourceContext", out var source)
                && source.ToString().Trim('"') == EndpointContext)
            {
                lock (_lines)
                {
                    _lines.Add(logEvent.RenderMessage());
                }
            }
        }

        public List<string> FromEndpoint()
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    /// <summary>A host with pgvector ready, the fake embedder in place and every setting a test names applied.</summary>
    public async Task<(WebApplicationFactory<Program> Host, SemanticRankingGate Gate)> ReadyAsync(
        CountingEmbedder embedder,
        WarningSink? logs = null,
        Action<AiOptions>? configure = null,
        Func<WebApplicationFactory<Program>, Task>? beforeStart = null,
        string? connectionString = null)
    {
        await FreshAsync(factory.ConnectionString);
        var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DATABASE_URL", OwnConnection(connectionString));

            builder.ConfigureServices(services =>
            {
                if (logs is not null)
                {
                    services.AddSingleton<ILogEventSink>(logs);
                }

                services.AddSingleton<IEmbeddingClient>(embedder);
                services.PostConfigure<AiOptions>(o =>
                {
                    o.EmbeddingDimensions = Dimensions;
                    configure?.Invoke(o);
                });
            });
        });
        if (beforeStart is not null)
        {
            await beforeStart(host);
        }

        var search = await StartAsync(host.Services);
        search.State.Should().Be(VectorSearchState.Ready, "the pinned test image has pgvector 0.8 or later");
        return (host, host.Services.GetRequiredService<SemanticRankingGate>());
    }

    /// <summary>The default tenant's type with its entries stored and indexed, so a search returns hits.</summary>
    public async Task<string> IndexedTypeAsync(WebApplicationFactory<Program> host)
    {
        var type = NewType("bnd");
        await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);
        var response = await (await AdminClientAsync(host, factory)).PostAsync($"/api/ai/index/{type}", null, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return type;
    }

    public static async Task<string> TenantAsync(IDocumentStore store)
    {
        var slug = $"bnd-{Guid.NewGuid():N}"[..12];
        await using var session = store.LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    public static Task<HttpResponseMessage> SearchAsync(
        WebApplicationFactory<Program> host, string type, string query, string? tenant = null, string extra = "limit=10") =>
        SendAsync(host, type, query, tenant, extra, Ct);

    /// <summary>A search the caller can walk away from: cancelling the token is the client disconnecting.</summary>
    public static Task<HttpResponseMessage> SearchCancellableAsync(
        WebApplicationFactory<Program> host, string type, string query, CancellationToken token, string? tenant = null) =>
        SendAsync(host, type, query, tenant, "limit=10", token);

    private static Task<HttpResponseMessage> SendAsync(
        WebApplicationFactory<Program> host, string type, string query, string? tenant, string extra, CancellationToken token)
    {
        // Each request has an address of its own, so the per address rate limit never answers for these tests.
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/public/{type}/semantic?q={Uri.EscapeDataString(query)}&{extra}");
        request.Headers.Add(TestRemoteIpFilter.Header, ShareLinkTestHost.NextIp());
        if (tenant is not null)
        {
            request.Headers.Add("X-Tenant", tenant);
        }

        return host.CreateClient().SendAsync(request, token);
    }

    public static async Task<int> HitsAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.GetProperty("results").GetArrayLength();
    }

    public static async Task<List<string>> SlugsAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return [.. body.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("slug").GetString()!)];
    }

    /// <summary>Holds an exclusive lock on a table, so a statement that reads it waits until this is disposed.</summary>
    public async Task<IAsyncDisposable> HoldTableLockAsync(string table = VectorsTable)
    {
        var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync(Ct);
        var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", connection, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        return new TableLock(connection, transaction);
    }

    private sealed class TableLock(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.RollbackAsync(Ct);
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    /// <summary>Statements of the given table the database is running now, optionally only the ones waiting on a lock.</summary>
    public async Task<long> StatementsAsync(string table, bool waitingOnLock) =>
        await ScalarAsync<long>(factory.ConnectionString,
            "select count(*) from pg_stat_activity where datname = current_database() and pid <> pg_backend_pid() "
            + $"and application_name = '{AppName}' and state = 'active' "
            + $"and query ilike '%{table[(table.IndexOf('.') + 1)..]}%' and query ilike '%order by%'"
            + (waitingOnLock ? " and wait_event_type = 'Lock'" : string.Empty));

    public Task<long> RankingStatementsAsync(bool waitingOnLock) => StatementsAsync("barako_ai_embedding_vectors_128", waitingOnLock);

    /// <summary>
    /// Waits for a task for a bounded time and names what was waited for when the time runs out, so a place that is
    /// never given back, or a waiter served in the wrong order, fails a named test and never stalls the run.
    /// </summary>
    public static async Task<T> WithinAsync<T>(Task<T> task, string what, int seconds = 20)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(seconds), Ct);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Gave up after {seconds} seconds waiting for {what}.");
        }
    }

    public static async Task WithinAsync(Task task, string what, int seconds = 20)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(seconds), Ct);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Gave up after {seconds} seconds waiting for {what}.");
        }
    }

    public static async Task UntilAsync(Func<bool> condition, string what) =>
        await UntilAsync(() => Task.FromResult(condition()), what);

    public static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Gave up waiting for {what}.");
            }

            await Task.Delay(50, Ct);
        }
    }
}
