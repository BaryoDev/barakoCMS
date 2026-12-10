using System.Diagnostics;
using System.Net;
using BarakoCMS.AI;
using BarakoCMS.AI.Features;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static BarakoCMS.Tests.SemanticBounds;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// With pgvector, <c>GET /api/public/{type}/semantic</c> ranks every indexed entry in the database, so what one
/// search may cost is bounded by a time limit on its database reads and by how many run at once. These tests make
/// a read slow by holding a lock on a table it reads, which the statement waits for, so none needs a large table.
/// The limits that count searches are in <see cref="SemanticSearchQueueTests"/>.
/// </summary>
[Collection("Integration2")]
public class SemanticSearchBoundsTests(IntegrationTestFixture factory)
{
    private readonly SemanticBounds _kit = new(factory);

    [Fact]
    public async Task A_ranking_that_runs_past_the_limit_answers_503_with_Retry_After_frees_the_connection_and_the_next_search_works()
    {
        var logs = new WarningSink();
        var (host, gate) = await _kit.ReadyAsync(new CountingEmbedder(), logs, o =>
        {
            o.SemanticSearchTimeoutSeconds = 1;
            o.SemanticSearchMaxConcurrentPerTenant = 2;
        });
        var type = await _kit.IndexedTypeAsync(host);
        using (var control = await SearchAsync(host, type, Words))
        {
            (await HitsAsync(control)).Should().BeGreaterThan(0, "the control: with no lock held the search ranks and finds the entry");
        }

        await using (var held = await _kit.HoldTableLockAsync())
        {
            var clock = Stopwatch.StartNew();
            using var response = await SearchAsync(host, type, Words);
            clock.Stop();
            var body = await response.Content.ReadAsStringAsync(Ct);

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, body);
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10),
                "the limit is 1 second, so the answer does not wait for the 30 second command timeout of the connection string");
            response.Headers.RetryAfter.Should().NotBeNull();
            response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(SemanticSearchEndpoint.TimeoutRetryAfterSeconds));
            response.Headers.CacheControl.Should().NotBeNull();
            response.Headers.CacheControl!.NoStore.Should().BeTrue("a refusal is never cached");
            response.Headers.ETag.Should().BeNull();
            body.Should().Be(SemanticSearchEndpoint.TimeoutMessage);
            body.Should().NotContainAny("SELECT", "barako_ai_embedding_vectors", type, "photovoltaic", "ORDER BY");

            (await _kit.RankingStatementsAsync(waitingOnLock: false)).Should().Be(0,
                "the database cancelled the statement, it did not leave it waiting on the lock");
        }

        var warnings = logs.FromEndpoint();
        warnings.Should().NotBeEmpty("the sink sees the endpoint's warnings");
        warnings.Should().ContainSingle("the timeout is logged once").Which.Should()
            .Contain(type).And.Contain("*DEFAULT*").And.NotContainAny("SELECT", "barako_ai_embedding_vectors", "photovoltaic");
        gate.HeldBy(StorageConstants.DefaultTenantId).Should().Be(0);

        using var next = await SearchAsync(host, type, Words);
        (await HitsAsync(next)).Should().BeGreaterThan(0, "the connection went back to the pool and the next search ranks");
    }

    [Fact]
    public async Task The_client_going_away_is_not_reported_as_a_timeout()
    {
        var logs = new WarningSink();
        var (host, gate) = await _kit.ReadyAsync(new CountingEmbedder(), logs, o =>
        {
            o.SemanticSearchTimeoutSeconds = 30;
            o.SemanticSearchMaxConcurrentPerTenant = 2;
        });
        var type = await _kit.IndexedTypeAsync(host);

        await using (var held = await _kit.HoldTableLockAsync())
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var search = SearchCancellableAsync(host, type, Words, cancel.Token);
            await UntilAsync(async () => await _kit.RankingStatementsAsync(waitingOnLock: true) == 1, "the ranking to wait on the lock");

            await cancel.CancelAsync();
            var failure = await Record.ExceptionAsync(() => WithinAsync(search, "the search the client left to end"));

            failure.Should().BeAssignableTo<OperationCanceledException>("the caller left");
            await UntilAsync(async () => await _kit.RankingStatementsAsync(waitingOnLock: false) == 0, "the database to drop the statement");
            await UntilAsync(() => gate.HeldBy(StorageConstants.DefaultTenantId) == 0, "the place to be given back");
        }

        logs.FromEndpoint().Should().BeEmpty("a client that leaves is not a slow ranking, and nothing else in this search warns");
        using var next = await SearchAsync(host, type, Words);
        (await HitsAsync(next)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_filter_read_that_runs_past_the_limit_answers_503_and_the_place_is_counted_while_it_waits()
    {
        var logs = new WarningSink();
        var (host, gate) = await _kit.ReadyAsync(new CountingEmbedder(), logs, o =>
        {
            o.SemanticSearchTimeoutSeconds = 2;
            o.SemanticSearchMaxConcurrentPerTenant = 2;
        });
        var type = await _kit.IndexedTypeAsync(host);
        const string filter = "limit=10&filter[Category][eq]=news";
        using (var control = await SearchAsync(host, type, Words, extra: filter))
        {
            (await HitsAsync(control)).Should().BeGreaterThan(0, "the control: the filter matches and the search ranks");
        }

        await using (var held = await _kit.HoldTableLockAsync(ContentTable))
        {
            var search = SearchAsync(host, type, Words, extra: filter);
            await UntilAsync(async () => await _kit.StatementsAsync(ContentTable, waitingOnLock: true) == 1, "the filter read to wait on the lock");
            gate.HeldBy(StorageConstants.DefaultTenantId).Should().Be(1, "the filter read holds a place while it waits");

            var clock = Stopwatch.StartNew();
            using var response = await WithinAsync(search, "the search search to be answered");
            clock.Stop();

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "the filter read is under the same limit, not the 30 seconds of the request session");
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the limit is 2 seconds, so the answer does not wait for the command timeout");
            response.Headers.RetryAfter.Should().NotBeNull();
        }

        logs.FromEndpoint().Should().ContainSingle("the timeout of the filter read is logged once");
        gate.HeldBy(StorageConstants.DefaultTenantId).Should().Be(0);
    }

    [Fact]
    public async Task A_host_without_vectors_counts_a_place_while_its_filter_read_waits()
    {
        await FreshAsync(factory.ConnectionString);
        var host = _kit.NotStartedHost(o => o.SemanticSearchMaxConcurrentPerTenant = 1);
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

        // The first request of a tenant reads the content table in the private-site check, before the endpoint
        // and before any place. The answer is cached per tenant, so one search first keeps that read out of the
        // lock below, and the only statement left to wait on it is the filter read.
        using (var control = await SearchAsync(host, type, Words, tenant, "limit=10&filter[Category][eq]=news"))
        {
            (await HitsAsync(control)).Should().BeGreaterThan(0, "the control: the filter matches and the stored vectors are ranked");
        }

        Task<HttpResponseMessage> search;
        await using (var held = await _kit.HoldTableLockAsync(ContentTable))
        {
            search = SearchAsync(host, type, Words, tenant, "limit=10&filter[Category][eq]=news");
            await UntilAsync(() => gate.HeldBy(tenant) == 1, "the search to hold a place for its filter read");
            await UntilAsync(async () => await _kit.StatementsAsync(ContentTable, waitingOnLock: true) == 1, "the filter read to wait on the lock");
            gate.HeldBy(tenant).Should().Be(1, "the filter read holds a place on the in-application path too");
        }

        using var response = await WithinAsync(search, "the search search to be answered");
        (await HitsAsync(response)).Should().BeGreaterThan(0);
        gate.HeldBy(tenant).Should().Be(0);
    }

    [Fact]
    public async Task A_host_that_ranks_in_the_application_takes_a_place_for_its_reads_and_is_refused_after_its_wait_without_one()
    {
        await FreshAsync(factory.ConnectionString);
        var host = _kit.NotStartedHost(o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 1;
            o.SemanticSearchQueueSeconds = 1;
        });
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = await TenantAsync(store);
        var type = NewType("bnd");
        var entries = await SeedAsync(store, tenant, type, Entries);
        foreach (var entry in entries)
        {
            await StoreEmbeddingDocumentAsync(store, tenant, entry);
        }

        var gate = host.Services.GetRequiredService<SemanticRankingGate>();
        using (var free = await SearchAsync(host, type, Words, tenant))
        {
            (await HitsAsync(free)).Should().BeGreaterThan(0, "with its place free the search ranks the stored documents");
        }

        using var taken = await gate.TryEnterAsync(tenant, Ct);
        taken.Should().NotBeNull();
        using var refused = await SearchAsync(host, type, Words, tenant);

        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the in-application path reads the database too, so it needs a place");
        gate.HeldBy(tenant).Should().Be(1, "the refused search took nothing, and the place the test holds is the only one");
        gate.QueuedBy(tenant).Should().Be(0, "the refused search left the queue after its wait");
    }

    [Fact]
    public async Task Each_tenant_is_ranked_its_own_entries_through_the_endpoint_and_never_another_tenants()
    {
        string a = string.Empty, b = string.Empty;
        var (host, _) = await _kit.ReadyAsync(new CountingEmbedder(), beforeStart: async h =>
        {
            var store = h.Services.GetRequiredService<IDocumentStore>();
            a = await TenantAsync(store);
            b = await TenantAsync(store);
            var type = NewType("bnd");
            Type = type;
            var ofA = await SeedAsync(store, a, type, ("a-solar", Words));
            var ofB = await SeedAsync(store, b, type, ("b-solar", Words), ("b-solar-two", Words));
            await StoreEmbeddingDocumentAsync(store, a, ofA[0]);
            foreach (var entry in ofB)
            {
                await StoreEmbeddingDocumentAsync(store, b, entry);
            }
        });

        using var forA = await SearchAsync(host, Type, Words, a);
        using var forB = await SearchAsync(host, Type, Words, b);

        var slugsA = await SlugsAsync(forA);
        var slugsB = await SlugsAsync(forB);
        slugsA.Should().NotBeEmpty();
        slugsA.Should().BeEquivalentTo(["a-solar"]);
        slugsB.Should().NotBeEmpty();
        slugsB.Should().BeEquivalentTo(["b-solar", "b-solar-two"]);
    }

    private string Type { get; set; } = string.Empty;

    [Fact]
    public async Task A_host_with_no_settings_still_answers_200_for_a_ranking_held_six_seconds_and_for_overlapping_searches()
    {
        var logs = new WarningSink();
        var (host, _) = await _kit.ReadyAsync(new CountingEmbedder(), logs);
        var type = await _kit.IndexedTypeAsync(host);

        Task<HttpResponseMessage>[] searches;
        await using (var held = await _kit.HoldTableLockAsync())
        {
            searches = [SearchAsync(host, type, Words), SearchAsync(host, type, Words), SearchAsync(host, type, Words)];
            await UntilAsync(async () => await _kit.RankingStatementsAsync(waitingOnLock: true) == 3, "three rankings to wait on the lock");
            await Task.Delay(TimeSpan.FromSeconds(6), Ct);
        }

        foreach (var search in await WithinAsync(Task.WhenAll(searches), "every search to be answered"))
        {
            using (search)
            {
                (await HitsAsync(search)).Should().BeGreaterThan(0, "master waited as long as the command timeout allowed, and so does a host with no settings");
            }
        }

        logs.FromEndpoint().Should().BeEmpty();
    }

    [Theory]
    [InlineData("success")]
    [InlineData("nothing-matched")]
    [InlineData("timeout")]
    [InlineData("cancellation")]
    public async Task The_place_is_given_back_whichever_way_the_search_ends(string how)
    {
        var (host, gate) = await _kit.ReadyAsync(new CountingEmbedder(), configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 1;
            o.SemanticSearchMaxConcurrent = 1;
            o.SemanticSearchQueueSeconds = 0;
            o.SemanticSearchTimeoutSeconds = how == "timeout" ? 1 : 30;
        });
        var type = await _kit.IndexedTypeAsync(host);

        IAsyncDisposable? held = how is "timeout" or "cancellation" ? await _kit.HoldTableLockAsync() : null;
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
                case "nothing-matched":
                    using (var none = await SearchAsync(host, type, Words, extra: "limit=10&filter[Category][eq]=no-such-category"))
                    {
                        (await HitsAsync(none)).Should().Be(0);
                    }

                    break;
                case "timeout":
                    var clock = Stopwatch.StartNew();
                    using (var slow = await SearchAsync(host, type, Words))
                    {
                        slow.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
                        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the limit is 1 second, not the command timeout");
                    }

                    break;
                default:
                    using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
                    {
                        var search = SearchCancellableAsync(host, type, Words, cancel.Token);
                        await UntilAsync(async () => await _kit.RankingStatementsAsync(waitingOnLock: true) == 1, "the ranking to wait on the lock");
                        gate.Held.Should().Be(1, "the one place is held while the ranking waits");
                        await cancel.CancelAsync();
                        await Record.ExceptionAsync(() => WithinAsync(search, "the search the client left to end"));
                    }

                    break;
            }

            await UntilAsync(() => gate.Held == 0, "the place to be given back");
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
        var (host, gate) = await _kit.ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 1;
            o.SemanticSearchMaxConcurrent = 1;
            o.SemanticSearchQueueSeconds = 0;
        });
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = await TenantAsync(store);
        var type = NewType("bnd");
        await SeedAsync(store, tenant, type);

        // Every place is taken, so a search that reached the gate would answer 429.
        using var taken = await gate.TryEnterAsync(tenant, Ct);
        taken.Should().NotBeNull();
        using (var control = await SearchAsync(host, type, Words, tenant))
        {
            control.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the control: a search that is admitted is refused now");
        }

        embedder.Calls.Should().Be(0, "every place is taken and there is no queue, so the search is refused before the embedding call");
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
        gate.HeldBy(tenant).Should().Be(1, "none of these took a place, and the one the test holds is still the only one");
    }

    [Fact]
    public async Task A_full_connection_pool_met_by_the_limited_session_answers_500_as_it_did_and_the_endpoint_logs_no_timeout()
    {
        var logs = new WarningSink();
        var embedder = new CountingEmbedder { HoldText = HoldQuery };
        var pooled = factory.ConnectionString.Replace(";Pooling=false", ";Pooling=true;Maximum Pool Size=3;Timeout=1", StringComparison.Ordinal);
        pooled.Should().Contain("Maximum Pool Size=3", "the fixture's connection string ends in the pooling setting this replaces");
        var (host, gate) = await _kit.ReadyAsync(embedder, logs, o => o.SemanticSearchMaxConcurrentPerTenant = 2, connectionString: pooled);
        var type = await _kit.IndexedTypeAsync(host);
        using (var control = await SearchAsync(host, type, Words))
        {
            (await HitsAsync(control)).Should().BeGreaterThan(0, "the control: with a free pool the search ranks");
        }

        // The search is held at the embedder, after the type lookup on the request session. The pool is taken
        // while it waits, so the first read that fails is the limited session's, inside the catch.
        var search = SearchAsync(host, type, HoldQuery);
        await embedder.WaitHeldAsync(1);
        var database = host.Services.GetRequiredService<IDocumentStore>().Storage.Database;
        var taken = new List<NpgsqlConnection>();
        HttpResponseMessage response;
        try
        {
            await UntilAsync(async () =>
            {
                try
                {
                    var connection = database.CreateConnection();
                    await connection.OpenAsync(Ct);
                    taken.Add(connection);
                }
                catch (NpgsqlException)
                {
                    // Something else in the host holds the connection for now, try again.
                }

                return taken.Count == 3;
            }, "the three connections of the pool");

            embedder.Release();
            response = await WithinAsync(search, "the search search to be answered");
        }
        finally
        {
            embedder.Release();
            foreach (var connection in taken)
            {
                await connection.DisposeAsync();
            }
        }

        using (response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, "a full pool is not a slow ranking, and master answered 500");
        }

        logs.FromEndpoint().Should().BeEmpty("a full pool met by the limited session is not reported as a ranking timeout");
        gate.HeldBy(StorageConstants.DefaultTenantId).Should().Be(0, "the place was given back on the way out");
    }
}
