using System.Net;
using System.Net.Http.Json;
using BarakoCMS.ExternalAuth;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BarakoCMS.Tests.Features.ExternalAuth;

/// <summary>The limit on the code exchange and the anonymous deletion routes reads its numbers from config (#1270).</summary>
[Collection("Integration1")]
public class SocialRateLimitTests
{
    private static readonly Lock Gate = new();
    private const string RendererKey = "renderer-key-for-social-0123456789abcdef";

    private static WebApplicationFactory<Program>? _host;
    private static WebApplicationFactory<Program>? _renderer;
    private static int _ipCounter = 100;

    public SocialRateLimitTests(IntegrationTestFixture fixture)
    {
        lock (Gate)
        {
            _host ??= fixture.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    { "Social:RateLimit:PermitLimit", "2" },
                    { "Social:RateLimit:WindowSeconds", "60" },
                    { "Social:RateLimit:ExchangePermitLimit", "3" },
                    { "Social:RateLimit:ExchangeWindowSeconds", "60" },
                    { "Facebook:AppSecret", SignedRequests.Secret },
                })));
            _renderer ??= fixture.WithSettings(new Dictionary<string, string?>
            {
                { "Social:RateLimit:ExchangePermitLimit", "3" },
                { "Social:RateLimit:ExchangeWindowSeconds", "60" },
                { "RateLimiting:Renderer:Key", RendererKey },
            });
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IConfiguration Config(params (string Key, string Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
        .Build();

    private static HttpClient Client(string? ip = null)
    {
        var client = _host!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, ip ?? $"203.0.113.{Interlocked.Increment(ref _ipCounter) % 250 + 1}");
        return client;
    }

    [Fact]
    public void The_limit_defaults_to_ten_per_sixty_seconds()
    {
        SocialRateLimit.PermitLimit(Config()).Should().Be(10);
        SocialRateLimit.Window(Config()).Should().Be(TimeSpan.FromSeconds(60));
        SocialRateLimit.Section.Should().Be("Social:RateLimit");
    }

    [Fact]
    public void The_exchange_limit_defaults_to_three_hundred_per_sixty_seconds_and_reads_its_own_keys()
    {
        SocialRateLimit.ExchangePermitLimit(Config()).Should().Be(300);
        SocialRateLimit.ExchangeWindow(Config()).Should().Be(TimeSpan.FromSeconds(60));

        var config = Config(("Social:RateLimit:ExchangePermitLimit", "40"), ("Social:RateLimit:ExchangeWindowSeconds", "7"),
            ("Social:RateLimit:PermitLimit", "2"), ("Social:RateLimit:WindowSeconds", "9"));
        SocialRateLimit.ExchangePermitLimit(config).Should().Be(40);
        SocialRateLimit.ExchangeWindow(config).Should().Be(TimeSpan.FromSeconds(7));
        SocialRateLimit.PermitLimit(config).Should().Be(2, "the deletion routes keep their own setting");
        SocialRateLimit.ExchangePermitLimit(Config(("Social:RateLimit:ExchangePermitLimit", "0"))).Should().Be(300);
    }

    [Fact]
    public void The_limit_reads_its_numbers_from_config()
    {
        var config = Config(("Social:RateLimit:PermitLimit", "3"), ("Social:RateLimit:WindowSeconds", "5"));

        SocialRateLimit.PermitLimit(config).Should().Be(3);
        SocialRateLimit.Window(config).Should().Be(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-4")]
    [InlineData("many")]
    public void A_value_that_is_not_a_positive_number_falls_back_to_the_default(string value)
    {
        var config = Config(("Social:RateLimit:PermitLimit", value), ("Social:RateLimit:WindowSeconds", value));

        SocialRateLimit.PermitLimit(config).Should().Be(10);
        SocialRateLimit.Window(config).Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task The_exchange_answers_429_after_the_configured_number_of_requests_from_one_address()
    {
        var client = Client();
        var other = Client();

        for (var i = 0; i < 3; i++)
        {
            (await client.PostAsJsonAsync("/api/auth/social/exchange", new { code = "nope", device = "d" }, Ct))
                .StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        (await client.PostAsJsonAsync("/api/auth/social/exchange", new { code = "nope", device = "d" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await other.PostAsJsonAsync("/api/auth/social/exchange", new { code = "nope", device = "d" }, Ct))
            .StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests, "another address has its own bucket");
    }

    [Fact]
    public async Task The_deletion_routes_are_limited_too()
    {
        var code = new string('a', 64);
        var post = Client();
        var get = Client();
        var choice = Client();

        for (var i = 0; i < 2; i++)
        {
            await post.PostAsync("/api/auth/facebook/data-deletion", new FormUrlEncodedContent(
                [new KeyValuePair<string, string>("signed_request", "bad")]), Ct);
            await get.GetAsync($"/api/auth/facebook/data-deletion/status/{code}", Ct);
            await choice.PostAsJsonAsync($"/api/auth/facebook/data-deletion/status/{code}", new { choice = "keep_account" }, Ct);
        }

        (await post.PostAsync("/api/auth/facebook/data-deletion", new FormUrlEncodedContent(
            [new KeyValuePair<string, string>("signed_request", "bad")]), Ct)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await get.GetAsync($"/api/auth/facebook/data-deletion/status/{code}", Ct)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await choice.PostAsJsonAsync($"/api/auth/facebook/data-deletion/status/{code}", new { choice = "keep_account" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    private static Task<HttpResponseMessage> Exchange(HttpClient client) =>
        client.PostAsJsonAsync("/api/auth/social/exchange", new { code = "nope" }, Ct);

    private static Task<HttpResponseMessage> DeletionStatus(HttpClient client) =>
        client.GetAsync($"/api/auth/facebook/data-deletion/status/{new string('a', 64)}", Ct);

    [Fact]
    public async Task The_exchange_and_the_deletion_routes_do_not_share_a_bucket()
    {
        var spent = Client();
        for (var i = 0; i < 2; i++) await DeletionStatus(spent);
        (await DeletionStatus(spent)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the deletion bucket of two is spent");

        // Three exchanges from the same address still pass: the exchange has a bucket of three.
        for (var i = 0; i < 3; i++)
        {
            (await Exchange(spent)).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        (await Exchange(spent)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // And the other way round: a spent exchange bucket leaves the deletion routes alone.
        var exchanged = Client();
        for (var i = 0; i < 4; i++) await Exchange(exchanged);
        (await Exchange(exchanged)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await DeletionStatus(exchanged)).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    // ---- the exchange behind a renderer ----

    private static HttpClient Renderer(string remote, string? key = RendererKey, string? visitor = null)
    {
        var client = _renderer!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, remote);
        if (key is not null) client.DefaultRequestHeaders.Add("X-Barako-Renderer-Key", key);
        if (visitor is not null) client.DefaultRequestHeaders.Add("X-Barako-Visitor-IP", visitor);
        return client;
    }

    private static async Task<HttpStatusCode> ExchangeAs(HttpClient client, string? visitor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/social/exchange")
        {
            Content = JsonContent.Create(new { code = "nope" }),
        };
        if (visitor is not null) request.Headers.TryAddWithoutValidation("X-Barako-Visitor-IP", visitor);
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private static async Task<List<HttpStatusCode>> ExchangeTimes(HttpClient client, int times, Func<int, string?>? visitor = null)
    {
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < times; i++) codes.Add(await ExchangeAs(client, visitor?.Invoke(i)));
        return codes;
    }

    [Fact]
    public async Task Two_visitors_behind_a_renderer_with_the_key_do_not_share_an_exchange_bucket()
    {
        var client = Renderer("2001:db8:5501:1::1");

        var first = await ExchangeTimes(client, 4, _ => "198.51.100.21");
        var second = await ExchangeTimes(client, 3, _ => "198.51.100.22");

        first.Take(3).Should().HaveCount(3).And.OnlyContain(c => c == HttpStatusCode.BadRequest);
        first[3].Should().Be(HttpStatusCode.TooManyRequests, "one visitor spends only its own bucket");
        second.Should().HaveCount(3).And.OnlyContain(c => c == HttpStatusCode.BadRequest, "the other visitor is not locked out");
    }

    [Fact]
    public async Task A_caller_without_the_key_cannot_pick_its_exchange_bucket_by_rotating_the_visitor_header()
    {
        var withNoKey = await ExchangeTimes(Renderer("2001:db8:5501:2::1", key: null), 4, i => $"198.51.100.{30 + i}");
        var withWrongKey = await ExchangeTimes(Renderer("2001:db8:5501:3::1", key: RendererKey + "x"), 4, i => $"198.51.100.{40 + i}");

        withNoKey.Take(3).Should().HaveCount(3).And.OnlyContain(c => c == HttpStatusCode.BadRequest);
        withNoKey[3].Should().Be(HttpStatusCode.TooManyRequests, "four made-up visitors from one address are one bucket");
        withWrongKey[3].Should().Be(HttpStatusCode.TooManyRequests, "a wrong key is an ordinary caller");
    }

    [Fact]
    public async Task A_renderer_that_names_no_usable_visitor_stays_on_its_address_bucket()
    {
        var unnamed = await ExchangeTimes(Renderer("2001:db8:5501:4::1"), 4);
        var junk = await ExchangeTimes(Renderer("2001:db8:5501:5::1"), 4, i => $"not-an-address-{i}");

        unnamed[3].Should().Be(HttpStatusCode.TooManyRequests, "no visitor named, so the address is counted as before");
        junk[3].Should().Be(HttpStatusCode.TooManyRequests, "a value that is not one IP literal is not believed");
    }

    private static DefaultHttpContext Context(string remote, string? key, string? visitor)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(remote);
        if (key is not null) context.Request.Headers["X-Barako-Renderer-Key"] = key;
        if (visitor is not null) context.Request.Headers["X-Barako-Visitor-IP"] = visitor;
        return context;
    }

    [Fact]
    public void The_exchange_key_is_the_named_visitor_only_for_a_caller_holding_the_renderer_key()
    {
        var hash = barakoCMS.Infrastructure.Security.RateLimitSetup.Hash(RendererKey);

        SocialRateLimit.ExchangeKey(Context("203.0.113.9", RendererKey, "198.51.100.7"), hash)
            .Should().Be("social-exchange|visitor|198.51.100.7");
        SocialRateLimit.ExchangeKey(Context("203.0.113.9", null, "198.51.100.7"), hash)
            .Should().Be("social-exchange-203.0.113.9", "no key, so the header is ignored");
        SocialRateLimit.ExchangeKey(Context("203.0.113.9", RendererKey, "198.51.100.7"), null)
            .Should().Be("social-exchange-203.0.113.9", "no key configured, so nobody is trusted");
        SocialRateLimit.ExchangeKey(Context("203.0.113.9", RendererKey, null), hash)
            .Should().Be("social-exchange-203.0.113.9");
    }
}
