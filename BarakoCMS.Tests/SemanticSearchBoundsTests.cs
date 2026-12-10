using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.AI;
using BarakoCMS.AI.Features;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Site;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// With pgvector, <c>GET /api/public/{type}/semantic</c> ranks every indexed entry in the database, so what one
/// search may cost is bounded by a time limit on that statement and by how many run at once. These tests make a
/// ranking slow by holding a lock on the vectors table, which the statement waits for, and make searches overlap
/// by holding the embedding call, so none of them needs a large table.
/// </summary>
[Collection("Integration2")]
public class SemanticSearchBoundsTests(IntegrationTestFixture factory)
{
    private const string Table = "public.barako_ai_embedding_vectors_128";

    /// <summary>The query text the embedder holds until it is released, so the searches that send it overlap.</summary>
    private const string HoldQuery = "hold photovoltaic renewable sunlight energy generation";

    private static readonly (string Slug, string Body)[] Entries =
    [
        ("solar", "photovoltaic renewable sunlight energy generation"),
        ("wind", "renewable wind turbine energy generation blades"),
        ("coffee", "espresso beans roast grinder barista"),
    ];

    /// <summary>The fake embedder, counting its calls, and holding or failing the ones a test names.</summary>
    private sealed class CountingEmbedder : IEmbeddingClient
    {
        private readonly FakeEmbeddingClient _inner = new();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _entered = new(0);
        private int _calls;

        public string? HoldText { get; init; }

        public string? FailText { get; init; }

        public bool Configured { get; set; } = true;

        public bool IsConfigured => Configured;

        public int Calls => Volatile.Read(ref _calls);

        public void Release() => _release.TrySetResult();

        /// <summary>Returns once <paramref name="count"/> held calls are waiting, so each of those searches holds its place.</summary>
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
            if (text == FailText)
            {
                throw new InvalidOperationException("the backend went away");
            }

            if (text == HoldText)
            {
                _entered.Release();
                await _release.Task.WaitAsync(ct);
            }

            return await _inner.EmbedAsync(text, ct);
        }
    }

    /// <summary>What the host logs at warning level and above, with the category, so the endpoint's lines can be read.</summary>
    private sealed class LogSink : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, string Message)> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Sink(LogSink owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Warning)
                {
                    return;
                }

                lock (owner.Lines)
                {
                    owner.Lines.Add((category, logLevel, formatter(state, exception)));
                }
            }
        }

        public List<string> FromSearch()
        {
            lock (Lines)
            {
                return Lines.Where(l => l.Category.Contains("SemanticSearchEndpoint")).Select(l => l.Message).ToList();
            }
        }
    }

    private async Task<(WebApplicationFactory<Program> Host, SemanticRankingGate Gate)> ReadyAsync(
        CountingEmbedder embedder, LogSink? logs = null, Action<AiOptions>? configure = null)
    {
        await FreshAsync(factory.ConnectionString);
        var host = factory.WithWebHostBuilder(builder =>
        {
            if (logs is not null)
            {
                builder.ConfigureLogging(l => l.AddProvider(logs));
            }

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IEmbeddingClient>(embedder);
                services.PostConfigure<AiOptions>(o =>
                {
                    o.EmbeddingDimensions = Dimensions;
                    configure?.Invoke(o);
                });
            });
        });
        var search = await StartAsync(host.Services);
        search.State.Should().Be(VectorSearchState.Ready, "the pinned test image has pgvector 0.8 or later");
        return (host, host.Services.GetRequiredService<SemanticRankingGate>());
    }

    /// <summary>The default tenant's type with its entries stored and indexed, so a search returns hits.</summary>
    private async Task<string> IndexedTypeAsync(WebApplicationFactory<Program> host)
    {
        var type = NewType("bnd");
        await SeedAsync(host.Services.GetRequiredService<IDocumentStore>(), StorageConstants.DefaultTenantId, type, Entries);
        var response = await (await AdminClientAsync(host, factory)).PostAsync($"/api/ai/index/{type}", null, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return type;
    }

    private static async Task<string> TenantAsync(IDocumentStore store)
    {
        var slug = $"bnd-{Guid.NewGuid():N}"[..12];
        await using var session = store.LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    private static Task<HttpResponseMessage> SearchAsync(
        WebApplicationFactory<Program> host, string type, string query, string? tenant = null, string extra = "limit=10") =>
        SendAsync(host, type, query, tenant, extra, Ct);

    /// <summary>A search the caller can walk away from: cancelling the token is the client disconnecting.</summary>
    private static Task<HttpResponseMessage> SearchCancellableAsync(
        WebApplicationFactory<Program> host, string type, string query, CancellationToken token) =>
        SendAsync(host, type, query, null, "limit=10", token);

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

    private static async Task<int> HitsAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.GetProperty("results").GetArrayLength();
    }

    /// <summary>Holds an exclusive lock on the vectors table, so a ranking statement waits for it until this is disposed.</summary>
    private async Task<IAsyncDisposable> HoldTableLockAsync()
    {
        var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync(Ct);
        var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"LOCK TABLE {Table} IN ACCESS EXCLUSIVE MODE", connection, transaction))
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

    /// <summary>The ranking statements the database is running now, optionally only the ones waiting on a lock.</summary>
    private async Task<long> RankingStatementsAsync(bool waitingOnLock) =>
        await ScalarAsync<long>(factory.ConnectionString,
            "select count(*) from pg_stat_activity where datname = current_database() and pid <> pg_backend_pid() "
            + "and state = 'active' and query like '%barako_ai_embedding_vectors_128%' and query like '%ORDER BY%'"
            + (waitingOnLock ? " and wait_event_type = 'Lock'" : string.Empty));

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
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

    [Fact]
    public async Task A_ranking_that_runs_past_the_limit_answers_503_with_Retry_After_frees_the_connection_and_the_next_search_works()
    {
        var logs = new LogSink();
        var (host, gate) = await ReadyAsync(new CountingEmbedder(), logs, o => o.SemanticSearchTimeoutSeconds = 1);
        var type = await IndexedTypeAsync(host);
        using (var control = await SearchAsync(host, type, Words))
        {
            (await HitsAsync(control)).Should().BeGreaterThan(0, "the control: with no lock held the search ranks and finds the entry");
        }

        await using (var held = await HoldTableLockAsync())
        {
            using var response = await SearchAsync(host, type, Words);
            var body = await response.Content.ReadAsStringAsync(Ct);

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, body);
            response.Headers.RetryAfter.Should().NotBeNull();
            response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(SemanticSearchEndpoint.TimeoutRetryAfterSeconds));
            response.Headers.CacheControl.Should().NotBeNull();
            response.Headers.CacheControl!.NoStore.Should().BeTrue("a refusal is never cached");
            response.Headers.ETag.Should().BeNull();
            body.Should().Be(SemanticSearchEndpoint.TimeoutMessage);
            body.Should().NotContainAny("SELECT", "barako_ai_embedding_vectors", type, "photovoltaic", "ORDER BY");

            (await RankingStatementsAsync(waitingOnLock: false)).Should().Be(0,
                "the database cancelled the statement, it did not leave it waiting on the lock");
        }

        var warnings = logs.FromSearch();
        warnings.Should().ContainSingle("the timeout is logged once").Which.Should()
            .Contain(type).And.Contain("*DEFAULT*").And.NotContainAny("SELECT", "barako_ai_embedding_vectors", "photovoltaic");
        gate.Held.Should().Be(0);

        using var next = await SearchAsync(host, type, Words);
        (await HitsAsync(next)).Should().BeGreaterThan(0, "the connection went back to the pool and the next search ranks");
    }

    [Fact]
    public async Task The_client_going_away_is_not_reported_as_a_timeout()
    {
        var logs = new LogSink();
        var (host, gate) = await ReadyAsync(new CountingEmbedder(), logs, o => o.SemanticSearchTimeoutSeconds = 30);
        var type = await IndexedTypeAsync(host);

        await using (var held = await HoldTableLockAsync())
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var search = SearchCancellableAsync(host, type, Words, cancel.Token);
            await UntilAsync(async () => await RankingStatementsAsync(waitingOnLock: true) == 1, "the ranking to wait on the lock");

            await cancel.CancelAsync();
            var failure = await Record.ExceptionAsync(() => search);

            failure.Should().BeAssignableTo<OperationCanceledException>("the caller left");
            await UntilAsync(async () => await RankingStatementsAsync(waitingOnLock: false) == 0, "the database to drop the statement");
            await UntilAsync(() => Task.FromResult(gate.Held == 0), "the place to be given back");
        }

        logs.FromSearch().Should().BeEmpty("a client that leaves is not a slow ranking, and nothing else in this search warns");
        using var next = await SearchAsync(host, type, Words);
        (await HitsAsync(next)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_search_past_the_per_tenant_number_answers_429_makes_no_model_call_and_another_tenant_is_not_refused()
    {
        var embedder = new CountingEmbedder { HoldText = HoldQuery };
        var (host, gate) = await ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 2;
            o.SemanticSearchMaxConcurrent = 8;
        });
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var busy = await TenantAsync(store);
        var quiet = await TenantAsync(store);
        var type = NewType("bnd");
        await SeedAsync(store, busy, type);
        await SeedAsync(store, quiet, type);

        try
        {
            var holding = new[] { SearchAsync(host, type, HoldQuery, busy), SearchAsync(host, type, HoldQuery, busy) };
            await embedder.WaitHeldAsync(2);
            embedder.Calls.Should().Be(2);
            gate.HeldBy(busy).Should().Be(2);

            using var refused = await SearchAsync(host, type, Words, busy);
            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, await refused.Content.ReadAsStringAsync(Ct));
            refused.Headers.RetryAfter.Should().NotBeNull();
            refused.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(SemanticSearchEndpoint.BusyRetryAfterSeconds));
            refused.Headers.CacheControl.Should().NotBeNull();
            refused.Headers.CacheControl!.NoStore.Should().BeTrue("a refusal is never cached");
            (await refused.Content.ReadAsStringAsync(Ct)).Should().Be(SemanticSearchEndpoint.BusyMessage);
            embedder.Calls.Should().Be(2, "a refused search makes no model call");

            using var other = await SearchAsync(host, type, Words, quiet);
            other.StatusCode.Should().Be(HttpStatusCode.OK, "another tenant has its own places");
            embedder.Calls.Should().Be(3);

            embedder.Release();
            foreach (var search in await Task.WhenAll(holding))
            {
                using (search)
                {
                    search.StatusCode.Should().Be(HttpStatusCode.OK);
                }
            }

            gate.Held.Should().Be(0);
        }
        finally
        {
            embedder.Release();
        }
    }

    [Fact]
    public async Task A_search_past_the_whole_process_number_answers_429_and_makes_no_model_call()
    {
        var embedder = new CountingEmbedder { HoldText = HoldQuery };
        var (host, gate) = await ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 2;
            o.SemanticSearchMaxConcurrent = 2;
        });
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var first = await TenantAsync(store);
        var second = await TenantAsync(store);
        var third = await TenantAsync(store);
        var type = NewType("bnd");
        foreach (var tenant in new[] { first, second, third })
        {
            await SeedAsync(store, tenant, type);
        }

        try
        {
            var holding = new[] { SearchAsync(host, type, HoldQuery, first), SearchAsync(host, type, HoldQuery, second) };
            await embedder.WaitHeldAsync(2);
            gate.HeldBy(third).Should().Be(0, "the third tenant holds nothing, so only the process number can refuse it");

            using var refused = await SearchAsync(host, type, Words, third);

            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, await refused.Content.ReadAsStringAsync(Ct));
            refused.Headers.RetryAfter.Should().NotBeNull();
            embedder.Calls.Should().Be(2, "a refused search makes no model call");

            embedder.Release();
            foreach (var search in await Task.WhenAll(holding))
            {
                using (search)
                {
                    search.StatusCode.Should().Be(HttpStatusCode.OK);
                }
            }
        }
        finally
        {
            embedder.Release();
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("error")]
    [InlineData("timeout")]
    [InlineData("cancellation")]
    public async Task The_place_is_given_back_whichever_way_the_search_ends(string how)
    {
        var embedder = new CountingEmbedder { FailText = "boom " + Words };
        var (host, gate) = await ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 1;
            o.SemanticSearchMaxConcurrent = 1;
            o.SemanticSearchTimeoutSeconds = how == "timeout" ? 1 : 30;
        });
        var type = await IndexedTypeAsync(host);

        IAsyncDisposable? held = how is "timeout" or "cancellation" ? await HoldTableLockAsync() : null;
        try
        {
            switch (how)
            {
                case "success":
                    using (var ok = await SearchAsync(host, type, Words))
                    {
                        (await HitsAsync(ok)).Should().BeGreaterThan(0);
                    }

                    break;
                case "error":
                    await Record.ExceptionAsync(async () => (await SearchAsync(host, type, "boom " + Words)).Dispose());
                    embedder.Calls.Should().BeGreaterThan(0, "the search got as far as the model call that failed");
                    break;
                case "timeout":
                    using (var slow = await SearchAsync(host, type, Words))
                    {
                        slow.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
                    }

                    break;
                default:
                    using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
                    {
                        var search = SearchCancellableAsync(host, type, Words, cancel.Token);
                        await UntilAsync(async () => await RankingStatementsAsync(waitingOnLock: true) == 1, "the ranking to wait on the lock");
                        gate.Held.Should().Be(1, "the one place is held while the ranking waits");
                        await cancel.CancelAsync();
                        await Record.ExceptionAsync(() => search);
                    }

                    break;
            }

            await UntilAsync(() => Task.FromResult(gate.Held == 0), "the place to be given back");
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync();
            }
        }

        using var next = await SearchAsync(host, type, Words);
        (await HitsAsync(next)).Should().BeGreaterThan(0, "the only place was given back, so the next search is not refused");
    }

    [Fact]
    public async Task The_cheap_refusals_answer_what_they_answered_before_with_no_place_taken_and_no_model_call()
    {
        var embedder = new CountingEmbedder();
        var (host, gate) = await ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 1;
            o.SemanticSearchMaxConcurrent = 1;
        });
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = await TenantAsync(store);
        var type = NewType("bnd");
        await SeedAsync(store, tenant, type);

        // Every place is taken, so a search that reached the gate would answer 429.
        using var taken = gate.TryEnter(tenant);
        taken.Should().NotBeNull();
        using (var control = await SearchAsync(host, type, Words, tenant))
        {
            control.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the control: a search that is admitted is refused now");
        }

        var calls = embedder.Calls;

        using (var notPublic = await SearchAsync(host, "no-such-" + type, Words, tenant))
        {
            notPublic.StatusCode.Should().Be(HttpStatusCode.NotFound, "a type that is not public is a 404 before any place is asked for");
        }

        using (var tooLong = await SearchAsync(host, type, new string('a', 501), tenant))
        {
            tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var badFilter = await SearchAsync(host, type, Words, tenant, extra: "filter[Nope][eq]=x"))
        {
            badFilter.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var tooShort = await SearchAsync(host, type, "a", tenant))
        {
            (await HitsAsync(tooShort)).Should().Be(0, "a query under two characters is an empty 200");
        }

        embedder.Configured = false;
        using (var moduleOff = await SearchAsync(host, type, Words, tenant))
        {
            (await HitsAsync(moduleOff)).Should().Be(0, "a module with no embedding backend answers an empty 200");
        }

        embedder.Calls.Should().Be(calls, "none of these made a model call");
        gate.Held.Should().Be(1, "none of these took a place, and the one the test holds is still the only one");
    }

    [Fact]
    public async Task A_host_that_ranks_in_the_application_takes_no_place()
    {
        await FreshAsync(factory.ConnectionString);
        var host = Host(factory, null, o => o.SemanticSearchMaxConcurrentPerTenant = 1);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = await TenantAsync(store);
        var type = NewType("bnd");
        var entries = await SeedAsync(store, tenant, type, Entries);
        foreach (var entry in entries)
        {
            await StoreEmbeddingDocumentAsync(store, tenant, entry);
        }

        host.Services.GetRequiredService<VectorSearch>().State.Should().Be(VectorSearchState.NotStarted,
            "the start step was not run, so search ranks the stored documents in the application");
        var gate = host.Services.GetRequiredService<SemanticRankingGate>();
        using var taken = gate.TryEnter(tenant);
        taken.Should().NotBeNull();

        using var response = await SearchAsync(host, type, Words, tenant);

        (await HitsAsync(response)).Should().BeGreaterThan(0, "the tenant's only place is held, and this path needs none");
        gate.Held.Should().Be(1);
    }
}
