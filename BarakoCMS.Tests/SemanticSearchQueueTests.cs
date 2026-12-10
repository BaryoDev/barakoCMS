using System.Diagnostics;
using System.Net;
using BarakoCMS.AI;
using BarakoCMS.AI.Features;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static BarakoCMS.Tests.SemanticBounds;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// How many semantic searches may read the database at once, and what a search does when no place is free: it waits
/// its turn for a short time and is then refused with 429. A ranking is held by a lock on the vectors table, so the
/// places stay taken for as long as a test needs, and a search waiting at the embedder holds none.
/// </summary>
[Collection("Integration2")]
public class SemanticSearchQueueTests(IntegrationTestFixture factory)
{
    private readonly SemanticBounds _kit = new(factory);

    private static readonly string Default = StorageConstants.DefaultTenantId;

    [Fact]
    public async Task Searches_waiting_at_the_embedder_hold_no_place_and_a_burst_of_them_is_all_served()
    {
        var embedder = new CountingEmbedder { HoldText = HoldQuery };
        var (host, gate) = await _kit.ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 2;
            o.SemanticSearchMaxConcurrent = 2;
            o.SemanticSearchQueueSeconds = 10;
        });
        var type = await _kit.IndexedTypeAsync(host);

        try
        {
            var searches = Enumerable.Range(0, 8).Select(_ => SearchAsync(host, type, HoldQuery)).ToArray();
            await embedder.WaitHeldAsync(8);
            gate.Held.Should().Be(0, "the embedding call holds no place");
            gate.HeldBy(Default).Should().Be(0);

            embedder.Release();
            foreach (var search in await WithinAsync(Task.WhenAll(searches), "every search to be answered"))
            {
                using (search)
                {
                    (await HitsAsync(search)).Should().BeGreaterThan(0, "a burst larger than the number of places waits its turn and is not refused");
                }
            }
        }
        finally
        {
            embedder.Release();
        }

        gate.Held.Should().Be(0);
    }

    [Fact]
    public async Task A_search_past_the_per_tenant_number_answers_429_at_once_when_the_wait_is_off_and_another_tenant_is_not_refused()
    {
        var embedder = new CountingEmbedder();
        var (host, gate) = await _kit.ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 2;
            o.SemanticSearchMaxConcurrent = 8;
            o.SemanticSearchQueueSeconds = 0;
        });
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var busy = await TenantAsync(store);
        var quiet = await TenantAsync(store);
        var type = NewType("bnd");
        await SeedAsync(store, busy, type);
        await SeedAsync(store, quiet, type);

        Task<HttpResponseMessage>[] holding;
        Task<HttpResponseMessage> other;
        await using (var locked = await _kit.HoldTableLockAsync())
        {
            holding = [SearchAsync(host, type, Words, busy), SearchAsync(host, type, Words, busy)];
            await UntilAsync(() => gate.HeldBy(busy) == 2, "two searches of the tenant to hold their places");

            using var refused = await SearchAsync(host, type, Words, busy);
            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, await refused.Content.ReadAsStringAsync(Ct));
            refused.Headers.RetryAfter.Should().NotBeNull();
            refused.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(SemanticSearchEndpoint.BusyRetryAfterSeconds));
            refused.Headers.CacheControl.Should().NotBeNull();
            refused.Headers.CacheControl!.NoStore.Should().BeTrue("a refusal is never cached");
            (await refused.Content.ReadAsStringAsync(Ct)).Should().Be(SemanticSearchEndpoint.BusyMessage);
            embedder.Calls.Should().Be(2, "the refused search made no embedding call, the two that hold places made one each");

            other = SearchAsync(host, type, Words, quiet);
            await UntilAsync(() => gate.HeldBy(quiet) == 1, "the other tenant to hold a place of its own");
        }

        foreach (var search in await WithinAsync(Task.WhenAll(holding.Append(other)), "every search to be answered"))
        {
            using (search)
            {
                search.StatusCode.Should().Be(HttpStatusCode.OK);
            }
        }

        gate.Held.Should().Be(0);
    }

    [Fact]
    public async Task A_search_past_the_whole_process_number_waits_then_answers_429_and_gives_back_the_tenant_place_it_took()
    {
        var embedder = new CountingEmbedder();
        var (host, gate) = await _kit.ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 2;
            o.SemanticSearchMaxConcurrent = 2;
            o.SemanticSearchQueueSeconds = 1;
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

        Task<HttpResponseMessage>[] holding;
        await using (var locked = await _kit.HoldTableLockAsync())
        {
            holding = [SearchAsync(host, type, Words, first), SearchAsync(host, type, Words, second)];
            await UntilAsync(() => gate.Held == 2, "two searches to hold the two places of the process");
            gate.HeldBy(third).Should().Be(0, "the third tenant holds nothing, so only the process number can refuse it");

            // Its queue has room, so it passes the check before the embedding call, takes a tenant place and
            // waits for a process place, and the gate itself refuses it when the wait ends.
            var calls = embedder.Calls;
            var waiting = SearchAsync(host, type, Words, third);
            await UntilAsync(() => gate.HeldBy(third) == 1, "the third search to hold its tenant place while it waits for the process");
            embedder.Calls.Should().Be(calls + 1, "the search made its embedding call before it met the gate");

            using var refused = await WithinAsync(waiting, "the waiting search to be answered");

            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, await refused.Content.ReadAsStringAsync(Ct));
            gate.HeldBy(third).Should().Be(0, "the tenant place of the refused search was given back");
            gate.QueuedBy(third).Should().Be(0);
        }

        foreach (var search in await WithinAsync(Task.WhenAll(holding), "every search to be answered"))
        {
            using (search)
            {
                search.StatusCode.Should().Be(HttpStatusCode.OK);
            }
        }
    }

    [Fact]
    public async Task A_search_waits_for_a_place_and_is_served_when_one_is_given_back_in_time()
    {
        var (host, gate) = await _kit.ReadyAsync(new CountingEmbedder(), configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 1;
            o.SemanticSearchQueueSeconds = 20;
        });
        var type = await _kit.IndexedTypeAsync(host);

        Task<HttpResponseMessage> first;
        Task<HttpResponseMessage> second;
        await using (var locked = await _kit.HoldTableLockAsync())
        {
            first = SearchAsync(host, type, Words);
            await UntilAsync(() => gate.HeldBy(Default) == 1, "the first search to hold the place");
            second = SearchAsync(host, type, Words);
            await UntilAsync(() => gate.QueuedBy(Default) == 1, "the second search to wait for a place");
        }

        using var one = await WithinAsync(first, "the first search to be answered");
        using var two = await WithinAsync(second, "the second search to be answered");
        (await HitsAsync(one)).Should().BeGreaterThan(0);
        (await HitsAsync(two)).Should().BeGreaterThan(0, "the second search waited and was not refused");
        gate.QueuedBy(Default).Should().Be(0);
    }

    [Fact]
    public async Task A_search_that_waits_longer_than_the_wait_setting_answers_429_with_Retry_After()
    {
        var logs = new WarningSink();
        var (host, gate) = await _kit.ReadyAsync(new CountingEmbedder(), logs, o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 1;
            o.SemanticSearchQueueSeconds = 1;
        });
        var type = await _kit.IndexedTypeAsync(host);

        Task<HttpResponseMessage> first;
        await using (var locked = await _kit.HoldTableLockAsync())
        {
            first = SearchAsync(host, type, Words);
            await UntilAsync(() => gate.HeldBy(Default) == 1, "the first search to hold the place");

            using var waited = await SearchAsync(host, type, Words);

            waited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the wait ended before a place was free");
            waited.Headers.RetryAfter.Should().NotBeNull();
            waited.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(SemanticSearchEndpoint.BusyRetryAfterSeconds));
            gate.QueuedBy(Default).Should().Be(0, "the refused search left the queue");
        }

        using var one = await WithinAsync(first, "the first search to be answered");
        (await HitsAsync(one)).Should().BeGreaterThan(0);
        logs.FromEndpoint().Should().BeEmpty("a refusal for want of a place is not a warning");
    }

    [Fact]
    public async Task A_client_that_leaves_while_it_waits_for_a_place_is_neither_a_429_nor_a_warning_and_takes_no_place()
    {
        var logs = new WarningSink();
        var (host, gate) = await _kit.ReadyAsync(new CountingEmbedder(), logs, o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 1;
            o.SemanticSearchQueueSeconds = 30;
        });
        var type = await _kit.IndexedTypeAsync(host);

        Task<HttpResponseMessage> first;
        await using (var locked = await _kit.HoldTableLockAsync())
        {
            first = SearchAsync(host, type, Words);
            await UntilAsync(() => gate.HeldBy(Default) == 1, "the first search to hold the place");

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var leaving = SearchCancellableAsync(host, type, Words, cancel.Token);
            await UntilAsync(() => gate.QueuedBy(Default) == 1, "the second search to wait for a place");
            await cancel.CancelAsync();
            var failure = await Record.ExceptionAsync(() => WithinAsync(leaving, "the search the client left to end"));

            failure.Should().BeAssignableTo<OperationCanceledException>("the caller left, it was not answered 429");
            await UntilAsync(() => gate.QueuedBy(Default) == 0, "the waiter to leave the queue");
            gate.HeldBy(Default).Should().Be(1, "the one holder is the only one holding a place");
        }

        using var one = await WithinAsync(first, "the first search to be answered");
        (await HitsAsync(one)).Should().BeGreaterThan(0);
        gate.HeldBy(Default).Should().Be(0, "the waiter that left took no place when the holder gave its place back");
        logs.FromEndpoint().Should().BeEmpty();
    }

    [Fact]
    public async Task A_full_queue_refuses_at_once_with_no_embedding_call_and_the_ones_in_it_are_served_when_the_lock_is_gone()
    {
        var embedder = new CountingEmbedder();
        var (host, gate) = await _kit.ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrentPerTenant = 1;
            o.SemanticSearchQueueSeconds = 30;
        });
        var type = await _kit.IndexedTypeAsync(host);
        var indexing = embedder.Calls;
        indexing.Should().Be(Entries.Length, "indexing embeds each entry once, and those calls are not the searches' own");

        var served = new List<Task<HttpResponseMessage>>();
        await using (var locked = await _kit.HoldTableLockAsync())
        {
            served.Add(SearchAsync(host, type, Words));
            await UntilAsync(() => gate.HeldBy(Default) == 1, "the first search to hold the place");
            embedder.Calls.Should().Be(indexing + 1, "with a place free the embedder is called once");
            for (var queued = 1; queued <= 4; queued++)
            {
                served.Add(SearchAsync(host, type, Words));
                var expected = queued;
                await UntilAsync(() => gate.QueuedBy(Default) == expected, $"{expected} searches to wait");
            }

            embedder.Calls.Should().Be(indexing + 5);
            var clock = Stopwatch.StartNew();
            using var refused = await SearchAsync(host, type, Words);

            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "four times the one place is four waiting, and a fifth finds the queue full");
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "a full queue refuses without waiting out the 30 seconds");
            embedder.Calls.Should().Be(indexing + 5, "the refused search made no embedding call");
        }

        foreach (var search in await WithinAsync(Task.WhenAll(served), "every search to be answered"))
        {
            using (search)
            {
                (await HitsAsync(search)).Should().BeGreaterThan(0);
            }
        }
    }

    [Fact]
    public async Task With_the_wait_off_a_search_is_refused_with_no_embedding_call_while_every_place_is_taken_and_served_when_one_is_free()
    {
        var embedder = new CountingEmbedder();
        var (host, gate) = await _kit.ReadyAsync(embedder, configure: o =>
        {
            o.SemanticSearchMaxConcurrent = 1;
            o.SemanticSearchQueueSeconds = 0;
        });
        var type = await _kit.IndexedTypeAsync(host);
        var indexing = embedder.Calls;

        Task<HttpResponseMessage> first;
        await using (var locked = await _kit.HoldTableLockAsync())
        {
            first = SearchAsync(host, type, Words);
            await UntilAsync(() => gate.Held == 1, "the first search to hold the only place");
            embedder.Calls.Should().Be(indexing + 1);

            using var refused = await SearchAsync(host, type, Words);

            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            embedder.Calls.Should().Be(indexing + 1, "every place is taken and there is no queue, so the search never reached the embedder");
        }

        using var one = await WithinAsync(first, "the first search to be answered");
        (await HitsAsync(one)).Should().BeGreaterThan(0);
        using var free = await SearchAsync(host, type, Words);
        (await HitsAsync(free)).Should().BeGreaterThan(0, "with the place free the search is served");
        embedder.Calls.Should().Be(indexing + 2);
    }
}
