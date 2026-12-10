using BarakoCMS.AI;
using BarakoCMS.AI.Features;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using static BarakoCMS.Tests.SemanticBounds;

namespace BarakoCMS.Tests;

/// <summary>
/// The numbers that bound how long and how many database reads of semantic search run: their defaults, how they
/// bind from configuration, what the host refuses at start, what the gate that counts places does, and which
/// exceptions count as a read that ran out of time.
/// </summary>
public class SemanticRankingGateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SemanticRankingGate Gate(int perTenant, int total, int queueSeconds = 0) =>
        new(Options.Create(new AiOptions
        {
            SemanticSearchMaxConcurrentPerTenant = perTenant,
            SemanticSearchMaxConcurrent = total,
            SemanticSearchQueueSeconds = queueSeconds,
        }));

    private static ServiceProvider ServicesWith(Dictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        new AiModule().ConfigureServices(services, config);
        return services.BuildServiceProvider();
    }

    // Bounded, so a place that is never given back fails a named test after a few seconds instead of stalling the run.
    private static Task<SemanticRankingGate.Place?> EnterAsync(SemanticRankingGate gate, string tenant) =>
        WithinAsync(gate.TryEnterAsync(tenant, Ct), $"a place of the gate for tenant {tenant}", 5);

    [Fact]
    public void The_defaults_keep_what_a_host_did_before_the_limits_existed()
    {
        var options = new AiOptions();

        options.SemanticSearchTimeoutSeconds.Should().BeNull("the reads run with the command timeout of the connection string");
        options.SemanticSearchMaxConcurrentPerTenant.Should().Be(0, "0 is off");
        options.SemanticSearchMaxConcurrent.Should().Be(0, "0 is off");
        options.SemanticSearchQueueSeconds.Should().Be(2);
        AiOptions.MaxSemanticSearchTimeoutSeconds.Should().Be(300);
        AiOptions.MaxSemanticSearchQueueSeconds.Should().Be(30);
    }

    [Fact]
    public async Task A_host_with_no_settings_gets_a_gate_that_never_refuses()
    {
        using var services = ServicesWith([]);
        var gate = services.GetRequiredService<SemanticRankingGate>();

        var places = new List<SemanticRankingGate.Place?>();
        for (var i = 0; i < 200; i++)
        {
            places.Add(await EnterAsync(gate, "a"));
        }

        places.Should().NotBeEmpty();
        places.Should().OnlyContain(p => p != null, "with both limits off there is nothing to refuse");
        gate.IsSaturated("a").Should().BeFalse();
        foreach (var place in places)
        {
            place!.Dispose();
        }
    }

    [Fact]
    public async Task The_settings_bind_from_the_module_section_and_the_gate_takes_its_numbers_from_them()
    {
        using var services = ServicesWith(new()
        {
            ["SemanticSearchTimeoutSeconds"] = "7",
            ["SemanticSearchMaxConcurrentPerTenant"] = "1",
            ["SemanticSearchMaxConcurrent"] = "3",
            ["SemanticSearchQueueSeconds"] = "0",
        });

        var options = services.GetRequiredService<IOptions<AiOptions>>().Value;
        options.SemanticSearchTimeoutSeconds.Should().Be(7);
        options.SemanticSearchMaxConcurrentPerTenant.Should().Be(1);
        options.SemanticSearchMaxConcurrent.Should().Be(3);
        options.SemanticSearchQueueSeconds.Should().Be(0);

        var gate = services.GetRequiredService<SemanticRankingGate>();
        using var first = await EnterAsync(gate, "a");
        first.Should().NotBeNull();
        (await EnterAsync(gate, "a")).Should().BeNull("the bound read from configuration is one place a tenant");
        using var b = await EnterAsync(gate, "b");
        using var c = await EnterAsync(gate, "c");
        b.Should().NotBeNull();
        c.Should().NotBeNull();
        (await EnterAsync(gate, "d")).Should().BeNull("the bound read from configuration is three places in all");
    }

    [Theory]
    [InlineData("SemanticSearchTimeoutSeconds", "0", "SemanticSearchTimeoutSeconds", false)]
    [InlineData("SemanticSearchTimeoutSeconds", "-1", "SemanticSearchTimeoutSeconds", false)]
    [InlineData("SemanticSearchTimeoutSeconds", "301", "SemanticSearchTimeoutSeconds", false)]
    [InlineData("SemanticSearchTimeoutSeconds", "1", "SemanticSearchTimeoutSeconds", true)]
    [InlineData("SemanticSearchTimeoutSeconds", "300", "SemanticSearchTimeoutSeconds", true)]
    [InlineData("SemanticSearchMaxConcurrentPerTenant", "-1", "concurrency", false)]
    [InlineData("SemanticSearchMaxConcurrentPerTenant", "0", "concurrency", true)]
    [InlineData("SemanticSearchMaxConcurrent", "-1", "concurrency", false)]
    [InlineData("SemanticSearchMaxConcurrent", "0", "concurrency", true)]
    [InlineData("SemanticSearchQueueSeconds", "-1", "SemanticSearchQueueSeconds", false)]
    [InlineData("SemanticSearchQueueSeconds", "31", "SemanticSearchQueueSeconds", false)]
    [InlineData("SemanticSearchQueueSeconds", "0", "SemanticSearchQueueSeconds", true)]
    [InlineData("SemanticSearchQueueSeconds", "30", "SemanticSearchQueueSeconds", true)]
    public void A_setting_outside_its_range_is_refused_when_the_options_are_read_and_the_edges_are_accepted(
        string key, string value, string named, bool accepted)
    {
        using var services = ServicesWith(new() { [key] = value });

        var read = () => services.GetRequiredService<IOptions<AiOptions>>().Value;

        if (accepted)
        {
            read.Should().NotThrow();
        }
        else
        {
            read.Should().Throw<OptionsValidationException>().WithMessage($"*{named}*");
        }
    }

    [Fact]
    public async Task A_per_tenant_number_above_the_process_number_acts_as_the_process_number()
    {
        using var services = ServicesWith(new()
        {
            ["SemanticSearchMaxConcurrentPerTenant"] = "5",
            ["SemanticSearchMaxConcurrent"] = "2",
            ["SemanticSearchQueueSeconds"] = "0",
        });
        services.GetRequiredService<IOptions<AiOptions>>().Value.SemanticSearchMaxConcurrentPerTenant.Should().Be(5, "it is accepted as set");
        var gate = services.GetRequiredService<SemanticRankingGate>();

        using var one = await EnterAsync(gate, "a");
        using var two = await EnterAsync(gate, "a");
        one.Should().NotBeNull();
        two.Should().NotBeNull();

        (await EnterAsync(gate, "a")).Should().BeNull("the process number is two, whatever the tenant's number says");
        gate.HeldBy("a").Should().Be(2, "the refused search gave back the tenant place it had taken");
    }

    [Fact]
    public async Task A_tenant_at_its_number_is_refused_and_another_tenant_is_not()
    {
        using var gate = Gate(perTenant: 2, total: 8);

        using var one = await EnterAsync(gate, "a");
        using var two = await EnterAsync(gate, "a");
        one.Should().NotBeNull();
        two.Should().NotBeNull();

        (await EnterAsync(gate, "a")).Should().BeNull("a third search of the tenant has no place");
        using var other = await EnterAsync(gate, "b");
        other.Should().NotBeNull("the count is per tenant");
        gate.HeldBy("a").Should().Be(2);
        gate.HeldBy("b").Should().Be(1);
    }

    [Fact]
    public async Task The_whole_process_at_its_number_refuses_a_tenant_that_holds_none_and_that_tenant_keeps_no_place()
    {
        using var gate = Gate(perTenant: 2, total: 2);

        using var one = await EnterAsync(gate, "a");
        using var two = await EnterAsync(gate, "b");
        one.Should().NotBeNull();
        two.Should().NotBeNull();

        (await EnterAsync(gate, "c")).Should().BeNull("two places are held in all and the tenant holds none");
        gate.Held.Should().Be(2);
        gate.HeldBy("c").Should().Be(0, "the tenant place taken first was given back when the process place was refused");
    }

    [Fact]
    public async Task A_place_given_back_is_given_back_once_and_the_next_search_gets_in()
    {
        using var gate = Gate(perTenant: 1, total: 1);

        var place = await EnterAsync(gate, "a");
        place.Should().NotBeNull();
        (await EnterAsync(gate, "a")).Should().BeNull();

        place!.Dispose();
        place.Dispose();

        gate.Held.Should().Be(0, "a second dispose gives back nothing");
        gate.HeldBy("a").Should().Be(0);
        using var next = await EnterAsync(gate, "a");
        next.Should().NotBeNull();
        (await EnterAsync(gate, "a")).Should().BeNull("the double dispose did not free a place that is held now");
    }

    [Fact]
    public async Task Both_leases_of_a_place_are_given_back()
    {
        using var gate = Gate(perTenant: 1, total: 1);
        var place = await EnterAsync(gate, "a");
        place.Should().NotBeNull();
        gate.Held.Should().Be(1);
        gate.HeldBy("a").Should().Be(1);

        place!.Dispose();

        gate.Held.Should().Be(0, "the process lease came back");
        gate.HeldBy("a").Should().Be(0, "the tenant lease came back");
    }

    [Fact]
    public async Task Many_threads_never_hold_more_than_the_permits_and_every_lease_comes_back()
    {
        using var gate = Gate(perTenant: 3, total: 5, queueSeconds: 30);
        var tenants = new[] { "a", "b", "c" };
        var inside = 0;
        var insideByTenant = new Dictionary<string, int>(tenants.ToDictionary(t => t, _ => 0));
        var worst = 0;
        var worstByTenant = 0;
        var done = 0;

        var work = Enumerable.Range(0, 90).Select(i => Task.Run(async () =>
        {
            var tenant = tenants[i % tenants.Length];
            SemanticRankingGate.Place? place = null;
            var giveUp = DateTime.UtcNow.AddSeconds(10);
            while (place is null)
            {
                place = await WithinAsync(gate.TryEnterAsync(tenant, Ct), $"a place for tenant {tenant}, which a lease that was never released would keep from it", 10);
                if (place is null)
                {
                    if (DateTime.UtcNow > giveUp)
                    {
                        throw new TimeoutException($"Gave up after 10 seconds retrying for a place of tenant {tenant}: a lease was never released.");
                    }

                    await Task.Delay(1, Ct);
                }
            }

            var now = Interlocked.Increment(ref inside);
            int byTenant;
            lock (insideByTenant)
            {
                byTenant = ++insideByTenant[tenant];
            }

            InterlockedMax(ref worst, now);
            InterlockedMax(ref worstByTenant, byTenant);
            await Task.Delay(2, Ct);
            lock (insideByTenant)
            {
                insideByTenant[tenant]--;
            }

            Interlocked.Decrement(ref inside);
            place.Dispose();
            Interlocked.Increment(ref done);
        }, Ct)).ToArray();
        await WithinAsync(Task.WhenAll(work), "the 90 searches to finish", 20);

        done.Should().Be(90);
        worst.Should().BeInRange(1, 5, "no more than the process number are ever inside");
        worstByTenant.Should().BeInRange(1, 3, "no more than the tenant number are ever inside");
        gate.Held.Should().Be(0, "a lease that is never released would show here");
        foreach (var tenant in tenants)
        {
            gate.HeldBy(tenant).Should().Be(0);
            gate.QueuedBy(tenant).Should().Be(0);
        }

        gate.Queued.Should().Be(0);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    [Fact]
    public async Task A_queued_waiter_is_served_oldest_first()
    {
        using var gate = Gate(perTenant: 1, total: 0, queueSeconds: 30);
        var holder = await EnterAsync(gate, "a");
        holder.Should().NotBeNull();

        var first = EnterAsync(gate, "a");
        await WaitUntilAsync(() => gate.QueuedBy("a") == 1);
        var second = EnterAsync(gate, "a");
        await WaitUntilAsync(() => gate.QueuedBy("a") == 2);

        holder!.Dispose();
        using var one = await WithinAsync(first, "the oldest waiter to be given the place the holder gave back", 5);
        one.Should().NotBeNull("the oldest waiter gets the place");
        second.IsCompleted.Should().BeFalse("the younger waiter is still waiting");

        one!.Dispose();
        using var two = await WithinAsync(second, "the younger waiter to be given the place the oldest gave back", 5);
        two.Should().NotBeNull();
    }

    [Fact]
    public async Task A_cancelled_waiter_takes_no_place_and_leaves_the_queue()
    {
        using var gate = Gate(perTenant: 1, total: 1, queueSeconds: 30);
        var holder = await EnterAsync(gate, "a");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = gate.TryEnterAsync("a", cancel.Token);
        await WaitUntilAsync(() => gate.QueuedBy("a") == 1);

        await cancel.CancelAsync();
        var failure = await Record.ExceptionAsync(() => WithinAsync(waiting, "the cancelled waiter to end", 5));

        failure.Should().BeAssignableTo<OperationCanceledException>("a client that left is not a refusal");
        gate.QueuedBy("a").Should().Be(0);
        holder!.Dispose();
        gate.Held.Should().Be(0, "the waiter that left took no place");
        gate.HeldBy("a").Should().Be(0);
        using var next = await EnterAsync(gate, "a");
        next.Should().NotBeNull();
    }

    [Fact]
    public async Task A_full_queue_refuses_at_once()
    {
        using var gate = Gate(perTenant: 1, total: 0, queueSeconds: 30);
        var holder = await EnterAsync(gate, "a");
        var queued = new List<Task<SemanticRankingGate.Place?>>();
        for (var i = 1; i <= 4; i++)
        {
            queued.Add(EnterAsync(gate, "a"));
            var expected = i;
            await WaitUntilAsync(() => gate.QueuedBy("a") == expected);
        }

        var refused = await EnterAsync(gate, "a");

        refused.Should().BeNull("the queue holds four times the permits and the fifth finds it full");
        gate.IsSaturated("a").Should().BeTrue("no place is free and the queue is full");
        holder!.Dispose();
        foreach (var waiter in queued)
        {
            (await WithinAsync(waiter, "a queued waiter to be served after the holder gave its place back", 5))?.Dispose();
        }
    }

    [Fact]
    public async Task A_wait_of_zero_refuses_at_once_and_the_queue_is_not_used()
    {
        using var gate = Gate(perTenant: 1, total: 1, queueSeconds: 0);
        using var holder = await EnterAsync(gate, "a");

        var refused = await EnterAsync(gate, "a");

        refused.Should().BeNull();
        gate.QueuedBy("a").Should().Be(0);
    }

    [Fact]
    public async Task A_waiter_whose_wait_ends_is_refused_and_leaves_the_queue()
    {
        using var gate = Gate(perTenant: 1, total: 0, queueSeconds: 1);
        using var holder = await EnterAsync(gate, "a");

        var refused = await EnterAsync(gate, "a");

        refused.Should().BeNull("one second passed and no place was given back");
        gate.QueuedBy("a").Should().Be(0);
    }

    [Fact]
    public async Task The_check_before_the_embedding_call_needs_no_place_free_and_a_full_queue()
    {
        using var gate = Gate(perTenant: 1, total: 4, queueSeconds: 30);
        gate.IsSaturated("a").Should().BeFalse("a place is free");

        var holder = await EnterAsync(gate, "a");
        gate.IsSaturated("a").Should().BeFalse("no place is free but the queue has room");
        gate.IsSaturated("b").Should().BeFalse("another tenant has a place");

        var queued = new List<Task<SemanticRankingGate.Place?>>();
        for (var i = 1; i <= 4; i++)
        {
            queued.Add(EnterAsync(gate, "a"));
            var expected = i;
            await WaitUntilAsync(() => gate.QueuedBy("a") == expected);
        }

        gate.IsSaturated("a").Should().BeTrue("no place is free and the queue is full");
        gate.IsSaturated("b").Should().BeFalse();
        holder!.Dispose();
        foreach (var waiter in queued)
        {
            (await WithinAsync(waiter, "a queued waiter to be served after the holder gave its place back", 5))?.Dispose();
        }
    }

    [Fact]
    public async Task With_a_wait_of_zero_the_check_is_true_exactly_when_no_place_is_free()
    {
        using var gate = Gate(perTenant: 0, total: 1, queueSeconds: 0);
        gate.IsSaturated("a").Should().BeFalse("a place is free, though the queue limit is 0");

        using var holder = await EnterAsync(gate, "a");

        gate.IsSaturated("a").Should().BeTrue("no place is free and the queue limit is 0, so the queue is full");
    }

    [Fact]
    public async Task A_gate_that_was_disposed_refuses_a_search_instead_of_throwing()
    {
        var gate = Gate(perTenant: 1, total: 1, queueSeconds: 1);
        gate.Dispose();

        var place = await EnterAsync(gate, "a");

        place.Should().BeNull("the host is stopping, which answers like a search with no place");
    }

    [Fact]
    public void A_blank_time_limit_is_read_as_not_set_and_a_malformed_one_is_refused()
    {
        using var blank = ServicesWith(new() { ["SemanticSearchTimeoutSeconds"] = string.Empty });
        blank.GetRequiredService<IOptions<AiOptions>>().Value.SemanticSearchTimeoutSeconds.Should().BeNull();

        using var text = ServicesWith(new() { ["SemanticSearchTimeoutSeconds"] = "soon" });
        var read = () => text.GetRequiredService<IOptions<AiOptions>>().Value;
        read.Should().Throw<Exception>("malformed text is not a number");
    }

    [Fact]
    public void The_check_is_false_when_both_limits_are_off()
    {
        using var gate = Gate(perTenant: 0, total: 0);

        gate.IsSaturated("a").Should().BeFalse();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string what = "")
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Gave up after 10 seconds waiting until {what}.");
            }

            await Task.Delay(10, Ct);
        }
    }

    private static PostgresException Postgres(string sqlState) =>
        new("canceling statement", "ERROR", "ERROR", sqlState);

    private static NpgsqlException Npgsql(string message, Exception inner) => new(message, inner);

    [Fact]
    public void A_command_timeout_of_npgsql_wrapped_by_marten_counts_as_running_out_of_time()
    {
        var timeout = Npgsql("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"));

        SemanticSearchEndpoint.RanOutOfTime(timeout, CancellationToken.None).Should().BeTrue();
        SemanticSearchEndpoint.RanOutOfTime(new InvalidOperationException("Marten", timeout), CancellationToken.None).Should().BeTrue("Marten wraps what Npgsql throws");
    }

    [Fact]
    public void A_client_that_left_is_never_a_timeout_even_when_the_exception_has_the_shape_of_one()
    {
        // A client that leaves while a new connection is starting up gets this shape with no cancellation in the chain.
        var shape = Npgsql("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"));
        using var left = new CancellationTokenSource();
        left.Cancel();

        SemanticSearchEndpoint.RanOutOfTime(shape, left.Token).Should().BeFalse("the token is cancelled, so nobody is waiting for an answer");
        SemanticSearchEndpoint.RanOutOfTime(shape, CancellationToken.None).Should().BeTrue("the same exception with a live request is a timeout");
        SemanticSearchEndpoint.RanOutOfTime(Postgres("57014"), left.Token).Should().BeFalse();
    }

    [Fact]
    public void A_statement_timeout_of_the_server_counts_as_running_out_of_time()
    {
        SemanticSearchEndpoint.RanOutOfTime(Postgres("57014"), CancellationToken.None).Should().BeTrue();
        SemanticSearchEndpoint.RanOutOfTime(new InvalidOperationException("Marten", Postgres("57014")), CancellationToken.None).Should().BeTrue();
    }

    [Fact]
    public void Everything_else_that_looks_like_a_timeout_does_not()
    {
        var cases = new Dictionary<string, Exception>
        {
            ["a full pool"] = Npgsql("The connection pool has been exhausted, either raise 'Max Pool Size' (currently 3) or 'Timeout' (currently 1) in the connection string.",
                new TimeoutException("The operation has timed out.")),
            ["a failed connect"] = Npgsql("Failed to connect to 127.0.0.1:5432", new TimeoutException("The operation has timed out.")),
            ["a refused connect"] = Npgsql("Failed to connect to 127.0.0.1:5432", new System.Net.Sockets.SocketException(111)),
            ["a cancelled task"] = new TaskCanceledException("A task was canceled."),
            ["a bare timeout"] = new TimeoutException("The operation has timed out."),
            ["a cancelled statement"] = new OperationCanceledException("Query was cancelled", Postgres("57014")),
            ["a cancelled statement wrapped"] = new InvalidOperationException("Marten", new OperationCanceledException("Query was cancelled", Postgres("57014"))),
            ["a cancelled read with a timeout inside"] = new OperationCanceledException(
                "Query was cancelled", Npgsql("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))),
            ["another database error"] = Postgres("23505"),
            ["the right wrapper with other text"] = Npgsql("Exception while reading from stream", new TimeoutException("timeout during reading attempt")),
            ["the right inner text with another wrapper"] = Npgsql("Exception while writing to stream", new TimeoutException("Timeout during reading attempt")),
            ["a plain exception"] = new InvalidOperationException("boom"),
        };

        foreach (var (name, exception) in cases)
        {
            SemanticSearchEndpoint.RanOutOfTime(exception, CancellationToken.None).Should().BeFalse(name);
        }
    }
}
