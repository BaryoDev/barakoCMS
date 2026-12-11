using System.Net;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Multitenancy;
using BarakoCMS.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// The HTTP factory's clients in a scratch run: each request is recorded and answered 200 with an empty body, and the
/// transport behind the client, which is a counting double here, is never reached. A call outside a run is untouched.
/// </summary>
public class OutboundCaptureHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The transport that must not be reached by a scratch run's call. It answers 202 so a call that got through is plain.</summary>
    internal sealed class Transport : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Answer());

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => Answer();

        private HttpResponseMessage Answer()
        {
            Interlocked.Increment(ref _calls);
            return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("real") };
        }
    }

    internal sealed class TypedClient(HttpClient client)
    {
        public HttpClient Client => client;
    }

    private const string Typed = nameof(TypedClient);
    private const string Sentry = "SentryForwardClient";

    /// <summary>A host with the factory's clients of each kind, all with <paramref name="transport"/> as the transport.</summary>
    internal static ServiceProvider Host(Transport transport, Action<IServiceCollection>? more = null) =>
        OutboundCaptureCheckTests.Boot(host: s =>
        {
            s.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => transport));
            s.AddHttpClient(HttpClientNames.ExternalApi).ConfigurePrimaryHttpMessageHandler(() => transport);
            s.AddHttpClient<TypedClient>().ConfigurePrimaryHttpMessageHandler(() => transport);
            new DiagnosticsModule().ConfigureServices(s, new ConfigurationBuilder().Build());
            s.AddHttpClient(Sentry).ConfigurePrimaryHttpMessageHandler(() => transport);
            more?.Invoke(s);
        }).BuildServiceProvider();

    private static IReadOnlyList<CapturedOutbound> ItemsOf(ServiceProvider provider, string slug) =>
        provider.GetRequiredService<OutboundCaptureRegistry>().Find(slug)!.Items;

    private static string NewRun(ServiceProvider provider)
    {
        var slug = ScratchTenants.NewSlug();
        provider.GetRequiredService<OutboundCaptureRegistry>().Begin(slug);
        return slug;
    }

    private static HttpRequestMessage Post(string url, string? body = null) =>
        new(HttpMethod.Post, url) { Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, HttpRequestMessage request)
    {
        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_named_client_in_a_scratch_run_records_the_request_answers_200_with_no_body_and_never_reaches_the_transport()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        (HttpStatusCode Status, string Body) answer;
        using (ScratchRunMark.Arm(slug))
        {
            answer = await SendAsync(client, Post("https://hooks.example.test/in/abc", """{"a":1}"""));
        }

        answer.Should().Be((HttpStatusCode.OK, string.Empty));
        transport.Calls.Should().Be(0);
        var item = ItemsOf(provider, slug).Should().ContainSingle().Subject;
        item.Kind.Should().Be("request");
        item.Tenant.Should().Be(slug);
        item.Fields["method"].Should().Be("POST");
        item.Fields["host"].Should().Be("hooks.example.test");
        item.Fields["path"].Should().Be("/in/abc");
        item.Fields["body"].Should().Be("""{"a":1}""");
    }

    [Fact]
    public async Task A_typed_client_in_a_scratch_run_is_captured_and_never_reaches_the_transport()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var typed = provider.GetRequiredService<IHttpClientFactory>().CreateClient(Typed);

        using (ScratchRunMark.Arm(slug))
        {
            (await SendAsync(typed, new HttpRequestMessage(HttpMethod.Get, "https://typed.example.test/v1/x"))).Status.Should().Be(HttpStatusCode.OK);
        }

        transport.Calls.Should().Be(0);
        ItemsOf(provider, slug).Should().ContainSingle().Which.Fields["host"].Should().Be("typed.example.test");
    }

    [Fact]
    public async Task A_client_made_with_no_name_in_a_scratch_run_is_captured_and_never_reaches_the_transport()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var plain = provider.GetRequiredService<IHttpClientFactory>().CreateClient();

        using (ScratchRunMark.Arm(slug))
        {
            (await SendAsync(plain, new HttpRequestMessage(HttpMethod.Get, "https://plain.example.test/"))).Status.Should().Be(HttpStatusCode.OK);
        }

        transport.Calls.Should().Be(0);
        ItemsOf(provider, slug).Should().ContainSingle().Which.Fields["host"].Should().Be("plain.example.test");
    }

    [Fact]
    public async Task A_name_nothing_registered_in_a_scratch_run_is_captured_and_never_reaches_the_transport()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var odd = provider.GetRequiredService<IHttpClientFactory>().CreateClient("nobody-registered-this");

        using (ScratchRunMark.Arm(slug))
        {
            (await SendAsync(odd, new HttpRequestMessage(HttpMethod.Get, "https://odd.example.test/"))).Status.Should().Be(HttpStatusCode.OK);
        }

        transport.Calls.Should().Be(0);
        ItemsOf(provider, slug).Should().ContainSingle();
    }

    [Fact]
    public async Task The_forwarding_client_of_the_diagnostics_module_is_captured_in_a_scratch_run()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(Sentry);

        using (ScratchRunMark.Arm(slug))
        {
            await SendAsync(client, Post("https://o1.ingest.example.test/api/2/store/", "{}"));
        }

        transport.Calls.Should().Be(0);
        ItemsOf(provider, slug).Should().ContainSingle().Which.Fields["host"].Should().Be("o1.ingest.example.test");
    }

    [Fact]
    public async Task A_call_outside_a_scratch_run_goes_through_to_the_transport_and_records_nothing()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        var answer = await SendAsync(client, Post("https://real.example.test/x", "{}"));

        answer.Should().Be((HttpStatusCode.Accepted, "real"));
        transport.Calls.Should().Be(1);
        ItemsOf(provider, slug).Should().BeEmpty("no mark was armed, so the open run was not asked");
    }

    [Fact]
    public async Task A_call_made_while_a_real_tenant_s_slug_is_armed_goes_through_to_the_transport()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        (HttpStatusCode Status, string Body) answer;
        using (ScratchRunMark.Arm("acme"))
        {
            ScratchRunMark.Slug.Should().BeNull("a slug that is not a scratch slug arms nothing");
            answer = await SendAsync(client, Post("https://real.example.test/x", "{}"));
        }

        answer.Should().Be((HttpStatusCode.Accepted, "real"));
        transport.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Credential_headers_are_left_out_and_the_others_are_kept()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);
        var request = Post("https://hooks.example.test/in", "{}");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer SECRET-BEARER");
        request.Headers.TryAddWithoutValidation("Cookie", "sid=SECRET-COOKIE");
        request.Headers.TryAddWithoutValidation("X-Api-Key", "SECRET-KEY");
        request.Headers.TryAddWithoutValidation("X-Barako-Signature", "sha256=SECRET-SIGNATURE");
        request.Headers.TryAddWithoutValidation("X-Trace", "trace-1");

        using (ScratchRunMark.Arm(slug))
        {
            await SendAsync(client, request);
        }

        var headers = ItemsOf(provider, slug).Single().Fields["headers"]!;
        headers.Should().Contain("X-Trace: trace-1").And.Contain("Content-Type:");
        headers.Should().NotContain("SECRET").And.NotContainAny("Authorization", "Cookie", "X-Api-Key", "X-Barako-Signature");
    }

    [Fact]
    public async Task The_query_values_the_user_info_and_the_fragment_of_the_address_are_not_kept_and_the_query_names_are()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        using (ScratchRunMark.Arm(slug))
        {
            await SendAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://user:SECRET-PASSWORD@hooks.example.test:8443/a/b?token=SECRET-QUERY#SECRET-FRAGMENT"));
        }

        var fields = ItemsOf(provider, slug).Single().Fields;
        fields["host"].Should().Be("hooks.example.test:8443");
        fields["path"].Should().Be("/a/b");
        fields["query"].Should().Be("token");
        string.Concat(fields.Values).Should().NotContain("SECRET");
    }

    [Theory]
    [InlineData("https://hooks.example.test/a?api_key=SECRET-ONE&page=2&token=SECRET-TWO", "api_key, page, token")]
    [InlineData("https://hooks.example.test/a?key%20name=SECRET-ONE&a%2Bb=SECRET-TWO", "key name, a+b")]
    [InlineData("https://hooks.example.test/a?x=1&x=SECRET-ONE&&flag", "x, x, (no value)")]
    [InlineData("https://hooks.example.test/a?abc123SECRET", "(no value)")]
    [InlineData("https://hooks.example.test/a?abc123SECRET&key=1&SECRET-TWO", "(no value), key, (no value)")]
    [InlineData("https://hooks.example.test/a?=SECRET&a=1&=", "(no name), a, (no name)")]
    [InlineData("https://hooks.example.test/a?a=1#SECRET-FRAGMENT", "a")]
    [InlineData("https://hooks.example.test/a?a=1&a=2&a=3", "a, a, a")]
    [InlineData("https://hooks.example.test/a?", "")]
    [InlineData("https://hooks.example.test/a", "")]
    public async Task A_request_keeps_the_names_of_its_query_parameters_and_never_their_values(string url, string names)
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        using (ScratchRunMark.Arm(slug))
        {
            await SendAsync(client, new HttpRequestMessage(HttpMethod.Get, url));
        }

        var fields = ItemsOf(provider, slug).Single().Fields;
        fields["query"].Should().Be(names);
        fields["path"].Should().Be("/a");
        string.Concat(fields.Values).Should().NotContain("SECRET");
    }

    [Fact]
    public async Task The_user_info_of_the_address_is_never_kept_in_any_field()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        using (ScratchRunMark.Arm(slug))
        {
            await SendAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://deploy-user:SECRET-PASSWORD@hooks.example.test/a?x=1"));
        }

        var fields = ItemsOf(provider, slug).Single().Fields;
        string.Concat(fields.Values).Should().NotContain("SECRET").And.NotContain("deploy-user");
        fields["host"].Should().Be("hooks.example.test");
    }

    private sealed class CollectedWarnings : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Sink(this);

        public void Dispose()
        {
        }

        private sealed class Sink(CollectedWarnings owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    lock (owner.Messages)
                    {
                        owner.Messages.Add(formatter(state, exception));
                    }
                }
            }
        }
    }

    [Fact]
    public async Task A_run_that_ended_gets_one_warning_for_the_refusals_and_one_for_the_pass_through_whatever_the_number_of_calls()
    {
        var transport = new Transport();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var logs = new CollectedWarnings();
        await using var provider = Host(transport, s =>
        {
            s.AddSingleton<TimeProvider>(clock);
            s.AddLogging(b => b.AddProvider(logs));
        });
        var (client, slug, registry, _) = OpenRun(provider);

        using (ScratchRunMark.Arm(slug))
        {
            registry.End(slug);
            for (var i = 0; i < 3; i++)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(client, Post("https://real.example.test/x", "{}")));
            }

            var refusals = logs.Messages.Where(m => m.Contains("which has ended, and was not sent")).ToList();
            refusals.Should().ContainSingle().Which.Should().Contain(slug).And.Contain("real.example.test");

            clock.Advance(OutboundCaptureHandler.EndedGrace);
            for (var i = 0; i < 3; i++)
            {
                await SendAsync(client, Post("https://real.example.test/x", "{}"));
            }

            logs.Messages.Where(m => m.Contains("is now treated as ordinary work")).Should().ContainSingle().Which.Should().Contain(slug);
        }

        logs.Messages.Where(m => m.Contains(slug)).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_run_whose_end_was_not_seen_is_refused_however_long_afterwards()
    {
        var transport = new Transport();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var provider = Host(transport, s => s.AddSingleton<TimeProvider>(clock));
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        using (ScratchRunMark.Arm(ScratchTenants.NewSlug()))
        {
            clock.Advance(TimeSpan.FromDays(400));
            await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(client, Post("https://real.example.test/x", "{}")));
        }

        transport.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_body_longer_than_one_field_may_hold_is_cut_and_the_capture_says_so()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        using (ScratchRunMark.Arm(slug))
        {
            await SendAsync(client, Post("https://hooks.example.test/in", new string('a', OutboundCaptureLimits.MaxFieldBytes + 500)));
        }

        var state = provider.GetRequiredService<OutboundCaptureRegistry>().Find(slug)!;
        Encoding.UTF8.GetByteCount(state.Items.Single().Fields["body"]!).Should().BeLessThanOrEqualTo(OutboundCaptureLimits.MaxFieldBytes);
        state.Truncated.Should().BeTrue();
    }

    [Fact]
    public async Task A_request_over_the_item_bound_is_answered_and_not_kept_and_the_capture_says_so()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var state = provider.GetRequiredService<OutboundCaptureRegistry>().Find(slug)!;
        for (var i = 0; i < OutboundCaptureLimits.MaxItems; i++)
        {
            state.Add("email", slug, new Dictionary<string, string?> { ["body"] = "x" });
        }

        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);
        (HttpStatusCode Status, string Body) answer;
        using (ScratchRunMark.Arm(slug))
        {
            answer = await SendAsync(client, Post("https://hooks.example.test/in", "{}"));
        }

        answer.Status.Should().Be(HttpStatusCode.OK);
        transport.Calls.Should().Be(0);
        state.Items.Should().HaveCount(OutboundCaptureLimits.MaxItems).And.NotContain(i => i.Kind == "request");
        state.Truncated.Should().BeTrue();
    }

    [Fact]
    public async Task A_synchronous_send_in_a_scratch_run_is_captured_too()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        HttpStatusCode status;
        using (ScratchRunMark.Arm(slug))
        {
            using var response = client.Send(Post("https://sync.example.test/in", "{}"), Ct);
            status = response.StatusCode;
        }

        status.Should().Be(HttpStatusCode.OK);
        transport.Calls.Should().Be(0);
        ItemsOf(provider, slug).Should().ContainSingle().Which.Fields["host"].Should().Be("sync.example.test");
    }

    private static (HttpClient Client, string Slug, OutboundCaptureRegistry Registry, CaptureState State) OpenRun(ServiceProvider provider)
    {
        var registry = provider.GetRequiredService<OutboundCaptureRegistry>();
        var slug = NewRun(provider);
        return (provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi), slug, registry, registry.Find(slug)!);
    }

    [Fact]
    public async Task A_call_made_just_after_the_run_ended_from_a_context_that_still_holds_its_mark_is_refused_and_never_reaches_the_transport()
    {
        var transport = new Transport();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var provider = Host(transport, s => s.AddSingleton<TimeProvider>(clock));
        var (client, slug, registry, state) = OpenRun(provider);

        using (ScratchRunMark.Arm(slug))
        {
            registry.End(slug);
            clock.Advance(OutboundCaptureHandler.EndedGrace - TimeSpan.FromTicks(1));

            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(client, Post("https://real.example.test/x", "{}")));
            refused.Message.Should().Contain("test run that has ended").And.Contain("not sent");
            Assert.Throws<InvalidOperationException>(() => client.Send(Post("https://real.example.test/x", "{}"), Ct));
        }

        transport.Calls.Should().Be(0);
        state.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_call_made_after_the_grace_from_a_context_that_still_holds_the_mark_reaches_the_transport_and_is_in_no_capture()
    {
        var transport = new Transport();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var provider = Host(transport, s => s.AddSingleton<TimeProvider>(clock));
        var (client, slug, registry, state) = OpenRun(provider);

        (HttpStatusCode Status, string Body) answer;
        using (ScratchRunMark.Arm(slug))
        {
            registry.End(slug);
            clock.Advance(OutboundCaptureHandler.EndedGrace);
            answer = await SendAsync(client, Post("https://real.example.test/x", "{}"));
        }

        answer.Should().Be((HttpStatusCode.Accepted, "real"), "a timer made during the run is ordinary work once the grace has passed");
        transport.Calls.Should().Be(1);
        state.Items.Should().BeEmpty();
        registry.Find(slug).Should().BeNull();
    }

    [Fact]
    public async Task A_call_of_a_live_run_with_no_capture_to_keep_it_in_is_refused_and_never_reaches_the_transport()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = ScratchTenants.NewSlug();
        ScratchRunMark.Open(slug);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        using (ScratchRunMark.Arm(slug))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(client, Post("https://real.example.test/x", "{}")));
        }

        transport.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_scratch_slug_whose_run_was_never_opened_is_refused_and_never_reaches_the_transport()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        using (ScratchRunMark.Arm(ScratchTenants.NewSlug()))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(client, Post("https://real.example.test/x", "{}")));
        }

        transport.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_call_made_during_the_run_from_a_task_that_outlives_the_arm_but_not_the_run_is_captured()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<(HttpStatusCode Status, string Body)> later;
        using (ScratchRunMark.Arm(slug))
        {
            later = Task.Run(async () =>
            {
                await release.Task;
                return await SendAsync(client, Post("https://hooks.example.test/in", "{}"));
            }, Ct);
        }

        release.SetResult();

        (await later).Status.Should().Be(HttpStatusCode.OK);
        transport.Calls.Should().Be(0);
        ItemsOf(provider, slug).Should().ContainSingle();
    }

    [Fact]
    public async Task Work_started_inside_a_run_with_Task_Run_keeps_the_mark()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        using (ScratchRunMark.Arm(slug))
        {
            await Task.Run(() => SendAsync(client, Post("https://hooks.example.test/in", "{}")), Ct);
        }

        transport.Calls.Should().Be(0);
        ItemsOf(provider, slug).Should().ContainSingle();
    }

    [Fact]
    public async Task Two_runs_at_the_same_time_each_capture_their_own_requests_and_only_those()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var first = NewRun(provider);
        var second = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        async Task RunAsync(string slug, string host)
        {
            using var armed = ScratchRunMark.Arm(slug);
            await Task.Yield();
            await SendAsync(client, new HttpRequestMessage(HttpMethod.Get, $"https://{host}/"));
        }

        await Task.WhenAll(RunAsync(first, "one.example.test"), RunAsync(second, "two.example.test"));

        ItemsOf(provider, first).Should().ContainSingle().Which.Fields["host"].Should().Be("one.example.test");
        ItemsOf(provider, second).Should().ContainSingle().Which.Fields["host"].Should().Be("two.example.test");
        transport.Calls.Should().Be(0);
    }

    /// <summary>
    /// The documented limit: work that does not flow the execution context has no mark, so its call is a real call.
    /// This pins it, so the limit is a decision and not a surprise. The transport is a double.
    /// </summary>
    [Fact]
    public async Task Work_that_does_not_flow_the_execution_context_has_no_mark_and_its_call_is_not_captured()
    {
        var transport = new Transport();
        await using var provider = Host(transport);
        var slug = NewRun(provider);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);

        Task<(HttpStatusCode Status, string Body)> unflowed;
        using (ScratchRunMark.Arm(slug))
        using (ExecutionContext.SuppressFlow())
        {
            unflowed = Task.Run(() => SendAsync(client, Post("https://hooks.example.test/in", "{}")), Ct);
        }

        (await unflowed).Status.Should().Be(HttpStatusCode.Accepted);
        transport.Calls.Should().Be(1);
        ItemsOf(provider, slug).Should().BeEmpty();
    }

    [Fact]
    public void The_mark_is_put_back_when_the_arm_is_disposed_and_a_nested_arm_restores_the_outer_one()
    {
        var outer = ScratchTenants.NewSlug();
        var inner = ScratchTenants.NewSlug();
        ScratchRunMark.Slug.Should().BeNull();

        using (ScratchRunMark.Arm(outer))
        {
            using (ScratchRunMark.Arm(inner))
            {
                ScratchRunMark.Slug.Should().Be(inner);
            }

            ScratchRunMark.Slug.Should().Be(outer);
        }

        ScratchRunMark.Slug.Should().BeNull();
    }

    [Fact]
    public void Adding_the_capture_twice_registers_one_default_handler()
    {
        var services = OutboundCaptureCheckTests.Boot();

        OutboundCaptureSwap.Add(services);

        services.Count(d => d.ServiceType == typeof(OutboundCaptureHandler)).Should().Be(1);
    }
}
