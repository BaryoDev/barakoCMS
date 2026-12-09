using System.Net;
using System.Net.Http.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using barakoCMS.Infrastructure.Security;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// Every rate limit is configuration, the defaults are the numbers that used to be hard coded, and a
/// configured renderer key gets its own global bucket so one barakoPress serving many sites does not
/// share one per-IP bucket (#823).
/// </summary>
/// <remarks>
/// The limiter tests run the real <see cref="RateLimitSetup.Configure"/> in a small in-memory host,
/// so a request past a limit costs microseconds and no database. <see cref="RateLimitWiringTests"/>
/// proves the full host reads the same section.
/// </remarks>
public class RateLimitSetupTests
{
    private const string Key = "renderer-key-for-tests-0123456789abcdef";
    private const string ClientIp = "203.0.113.20";
    private const string IpHeader = "X-Test-Ip";

    /// <summary>Later settings replace earlier ones with the same key.</summary>
    private static IConfiguration Config(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>();
        foreach (var (key, value) in settings)
            values[$"RateLimiting:{key}"] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static async Task<IHost> StartHost(IConfiguration configuration)
    {
        var settings = RateLimitSetup.Read(configuration);
        return await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddRateLimiter(o => RateLimitSetup.Configure(o, settings));
                });
                web.Configure(app =>
                {
                    app.Use(async (ctx, next) =>
                    {
                        ctx.Connection.RemoteIpAddress = IPAddress.Parse(
                            ctx.Request.Headers.TryGetValue(IpHeader, out var ip) ? ip.ToString() : ClientIp);
                        await next();
                    });
                    app.UseRouting();
                    app.UseRateLimiter();
                    app.UseEndpoints(e =>
                    {
                        e.MapGet("/", () => "ok");
                        e.MapPost("/auth", () => "ok").RequireRateLimiting(RateLimitSetup.AuthPolicy);
                        e.MapPost("/refresh", () => "ok").RequireRateLimiting(RateLimitSetup.RefreshPolicy);
                        e.MapPost("/batch", () => "ok").RequireRateLimiting(RateLimitSetup.BatchPolicy);
                        e.MapPost("/registration", () => "ok").RequireRateLimiting(RateLimitSetup.RegistrationPolicy);
                        e.MapPost("/site-share", () => "ok").RequireRateLimiting(RateLimitSetup.SiteSharePolicy);
                    });
                });
            })
            .StartAsync();
    }

    private static async Task<HttpStatusCode> Send(HttpClient client, string? key = null, string path = "/", string ip = ClientIp)
    {
        var request = new HttpRequestMessage(path == "/" ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.Add(IpHeader, ip);
        if (key is not null)
            request.Headers.Add(RateLimitSetup.RendererHeader, key);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<List<HttpStatusCode>> SendMany(HttpClient client, int count, string? key = null, string path = "/", string ip = ClientIp)
    {
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < count; i++)
            codes.Add(await Send(client, key, path, ip));
        return codes;
    }

    [Fact]
    public void The_defaults_are_the_limits_that_were_hard_coded()
    {
        var settings = RateLimitSetup.Read(Config());

        settings.Global.Should().Be(new RateLimitWindow(100, 60, 10));
        settings.Auth.Should().Be(new RateLimitWindow(5, 900, 0));
        settings.Refresh.Should().Be(new RateLimitWindow(60, 900, 0));
        settings.Batch.Should().Be(new RateLimitWindow(20, 60, 0));
        settings.Registration.Should().Be(new RateLimitWindow(5, 3600, 0));
        settings.SiteShare.Should().Be(new RateLimitWindow(10, 60, 0));
        settings.AuthRenderer.Should().BeNull("the shared sign-in ceiling for a renderer's visitors is off unless an operator sets it");
        settings.RegistrationRenderer.Should().Be(new RateLimitWindow(100, 3600, 0));
        settings.RendererKey.Should().BeNull("no key configured means no renderer partition");
    }

    [Fact]
    public async Task Six_refreshes_do_not_use_up_the_sign_in_limit()
    {
        using var host = await StartHost(Config());
        var client = host.GetTestClient();

        var refreshes = await SendMany(client, 6, path: "/refresh");
        var login = await Send(client, path: "/auth");

        refreshes.Should().HaveCount(6);
        refreshes.Should().OnlyContain(c => c == HttpStatusCode.OK, "a refresh has a limit of its own, well above five");
        login.Should().Be(HttpStatusCode.OK, "refreshes are counted apart from login");
    }

    [Fact]
    public async Task The_sixth_login_in_the_window_is_still_refused()
    {
        using var host = await StartHost(Config());
        var client = host.GetTestClient();

        var logins = await SendMany(client, 6, path: "/auth");

        logins.Take(5).Should().OnlyContain(c => c == HttpStatusCode.OK);
        logins[5].Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Refreshes_alone_past_their_limit_are_refused()
    {
        using var host = await StartHost(Config());
        var client = host.GetTestClient();

        var refreshes = await SendMany(client, 61, path: "/refresh");

        refreshes.Take(60).Should().OnlyContain(c => c == HttpStatusCode.OK);
        refreshes[60].Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public void A_configured_value_replaces_only_its_own_default()
    {
        var settings = RateLimitSetup.Read(Config(("Global:PermitLimit", "600")));

        settings.Global.Should().Be(new RateLimitWindow(600, 60, 10));
        settings.Auth.Should().Be(RateLimitSetup.DefaultAuth);
    }

    [Fact]
    public void A_configured_refresh_value_is_honoured_and_the_auth_value_does_not_govern_it()
    {
        var settings = RateLimitSetup.Read(Config(
            ("Refresh:PermitLimit", "7"), ("Refresh:WindowSeconds", "30"), ("Auth:PermitLimit", "2")));

        settings.Refresh.Should().Be(new RateLimitWindow(7, 30, 0));
        settings.Auth.Should().Be(new RateLimitWindow(2, 900, 0));
    }

    [Theory]
    [InlineData("Refresh:PermitLimit", "0")]
    [InlineData("Refresh:WindowSeconds", "0")]
    public void An_invalid_refresh_value_fails_at_startup_naming_the_setting(string key, string value)
    {
        var read = () => RateLimitSetup.Read(Config((key, value)));

        read.Should().Throw<InvalidOperationException>().WithMessage($"*RateLimiting:{key}*");
    }

    [Theory]
    [InlineData("Global:PermitLimit", "0")]
    [InlineData("Global:PermitLimit", "-1")]
    [InlineData("Global:WindowSeconds", "0")]
    [InlineData("Global:QueueLimit", "-1")]
    [InlineData("Auth:PermitLimit", "0")]
    [InlineData("Auth:WindowSeconds", "-60")]
    [InlineData("Auth:Renderer:PermitLimit", "-1")]
    [InlineData("Auth:Renderer:WindowSeconds", "0")]
    [InlineData("Auth:Renderer:QueueLimit", "-1")]
    [InlineData("Batch:PermitLimit", "0")]
    [InlineData("Registration:WindowSeconds", "0")]
    [InlineData("Registration:Renderer:PermitLimit", "0")]
    [InlineData("Registration:Renderer:WindowSeconds", "0")]
    [InlineData("Renderer:PermitLimit", "0")]
    [InlineData("SiteShare:PermitLimit", "0")]
    [InlineData("Global:PermitLimit", "lots")]
    public void An_invalid_value_fails_at_startup_naming_the_setting(string key, string value)
    {
        var read = () => RateLimitSetup.Read(Config((key, value)));

        read.Should().Throw<InvalidOperationException>(
                "a zero or a typo must stop the host rather than remove or break the limit")
            .WithMessage($"*RateLimiting:{key}*");
    }

    [Fact]
    public void A_sign_in_ceiling_of_zero_is_accepted_and_means_off()
    {
        var settings = RateLimitSetup.Read(Config(("Auth:Renderer:PermitLimit", "0")));

        settings.AuthRenderer.Should().BeNull("zero turns the ceiling off, for this one limit only");
        settings.ToString().Should().Contain("AuthRenderer = off");
    }

    [Fact]
    public void A_sign_in_ceiling_takes_a_900_second_window_and_no_queue_unless_they_are_set()
    {
        RateLimitSetup.Read(Config(("Auth:Renderer:PermitLimit", "50"))).AuthRenderer
            .Should().Be(new RateLimitWindow(50, 900, 0));
        RateLimitSetup.Read(Config(
                ("Auth:Renderer:PermitLimit", "50"), ("Auth:Renderer:WindowSeconds", "60"), ("Auth:Renderer:QueueLimit", "2"))).AuthRenderer
            .Should().Be(new RateLimitWindow(50, 60, 2));
    }

    [Fact]
    public void A_zero_limit_is_still_refused_for_every_other_section()
    {
        var read = () => RateLimitSetup.Read(Config(("Registration:Renderer:PermitLimit", "0")));

        read.Should().Throw<InvalidOperationException>().WithMessage("*RateLimiting:Registration:Renderer:PermitLimit*");
    }

    [Fact]
    public void A_short_renderer_key_fails_at_startup_without_printing_the_key()
    {
        const string shortKey = "short-renderer-secret";

        var read = () => RateLimitSetup.Read(Config(("Renderer:Key", shortKey)));

        read.Should().Throw<InvalidOperationException>()
            .WithMessage("*RateLimiting:Renderer:Key*")
            .Which.Message.Should().NotContain(shortKey);
    }

    [Fact]
    public void The_settings_never_print_the_renderer_key()
    {
        var settings = RateLimitSetup.Read(Config(("Renderer:Key", Key)));

        settings.RendererKey.Should().Be(Key);
        settings.ToString().Should().NotContain(Key, "a record's generated ToString would log the secret");
    }

    [Theory]
    [InlineData("Auth:PermitLimit", "6", "RateLimiting:Auth")]
    [InlineData("Auth:WindowSeconds", "60", "RateLimiting:Auth")]
    [InlineData("Registration:PermitLimit", "50", "RateLimiting:Registration")]
    public void Loosening_auth_or_registration_warns(string key, string value, string named)
    {
        var warnings = RateLimitSetup.Warnings(RateLimitSetup.Read(Config((key, value))));

        warnings.Should().HaveCount(1);
        warnings[0].Should().Contain(named);
    }

    [Fact]
    public void The_defaults_and_tighter_limits_do_not_warn()
    {
        RateLimitSetup.Warnings(RateLimitSetup.Read(Config())).Should().BeEmpty();
        RateLimitSetup.Warnings(RateLimitSetup.Read(Config(
            ("Auth:PermitLimit", "3"),
            ("Registration:PermitLimit", "2"),
            ("Global:PermitLimit", "5000")))).Should().BeEmpty(
            "tightening is always fine, and Global is not a guessing limit");
    }

    [Fact]
    public async Task The_101st_request_in_a_minute_is_refused_under_the_default_permit_limit()
    {
        // The default queue of 10 would hold the 101st request until the window ends, so it is
        // turned off here; the permit limit and window are the defaults.
        using var host = await StartHost(Config(("Global:QueueLimit", "0")));
        var client = host.GetTestClient();

        var codes = await SendMany(client, 100);
        codes.Should().HaveCount(100).And.OnlyContain(c => c == HttpStatusCode.OK);

        (await Send(client)).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_configured_global_limit_applies()
    {
        using var host = await StartHost(Config(("Global:PermitLimit", "3"), ("Global:QueueLimit", "0")));
        var client = host.GetTestClient();

        var codes = await SendMany(client, 3);
        codes.Should().HaveCount(3).And.OnlyContain(c => c == HttpStatusCode.OK);

        (await Send(client)).Should().Be(HttpStatusCode.TooManyRequests);
        (await Send(client, ip: "203.0.113.21")).Should().Be(HttpStatusCode.OK, "another IP has its own bucket");
    }

    private static IConfiguration WithRenderer(params (string Key, string Value)[] extra) => Config(
        new[]
        {
            ("Global:PermitLimit", "3"),
            ("Global:QueueLimit", "0"),
            ("Renderer:Key", Key),
            ("Renderer:PermitLimit", "10"),
            ("Renderer:QueueLimit", "0"),
        }.Concat(extra).ToArray());

    [Fact]
    public async Task The_renderer_key_is_counted_in_its_own_bucket_and_not_against_the_ip()
    {
        using var host = await StartHost(WithRenderer());
        var client = host.GetTestClient();

        var plain = await SendMany(client, 4);
        plain.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests);

        var keyed = await SendMany(client, 8, key: Key);
        keyed.Should().HaveCount(8).And.OnlyContain(c => c == HttpStatusCode.OK,
            "this IP's bucket is spent, and the keyed requests are served from the renderer bucket");
    }

    [Fact]
    public async Task Keyed_requests_leave_the_ip_bucket_untouched()
    {
        using var host = await StartHost(WithRenderer());
        var client = host.GetTestClient();

        var keyed = await SendMany(client, 8, key: Key);
        keyed.Should().HaveCount(8).And.OnlyContain(c => c == HttpStatusCode.OK);

        var plain = await SendMany(client, 3);
        plain.Should().HaveCount(3).And.OnlyContain(c => c == HttpStatusCode.OK,
            "eight keyed requests from this IP spent nothing from its bucket of three");
    }

    [Fact]
    public async Task The_renderer_bucket_has_its_own_limit()
    {
        using var host = await StartHost(WithRenderer(("Renderer:PermitLimit", "2")));
        var client = host.GetTestClient();

        var keyed = await SendMany(client, 3, key: Key);
        keyed.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests);

        (await Send(client)).Should().Be(HttpStatusCode.OK, "the IP bucket is separate and still has permits");
    }

    [Fact]
    public async Task A_wrong_key_is_counted_against_the_ip()
    {
        using var host = await StartHost(WithRenderer());
        var client = host.GetTestClient();

        var wrong = await SendMany(client, 3, key: Key + "x");
        wrong.Should().HaveCount(3).And.OnlyContain(c => c == HttpStatusCode.OK);

        (await Send(client)).Should().Be(HttpStatusCode.TooManyRequests,
            "the three wrong-key requests spent this IP's bucket");
        (await Send(client, key: Key[..^1])).Should().Be(HttpStatusCode.TooManyRequests,
            "a prefix of the key is a wrong key");
    }

    [Fact]
    public async Task With_no_key_configured_the_header_is_ignored()
    {
        using var host = await StartHost(Config(("Global:PermitLimit", "3"), ("Global:QueueLimit", "0")));
        var client = host.GetTestClient();

        var codes = await SendMany(client, 3);
        codes.Should().HaveCount(3).And.OnlyContain(c => c == HttpStatusCode.OK);

        (await Send(client, key: Key)).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("/auth", "Auth")]
    [InlineData("/batch", "Batch")]
    public async Task The_endpoint_policies_still_limit_per_ip_with_a_valid_key(string path, string section)
    {
        using var host = await StartHost(WithRenderer(($"{section}:PermitLimit", "2")));
        var client = host.GetTestClient();

        var keyed = await SendMany(client, 3, key: Key, path: path);
        keyed.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task The_registration_policy_counts_nothing_before_the_tenant_is_known()
    {
        using var host = await StartHost(WithRenderer(("Registration:PermitLimit", "2")));
        var client = host.GetTestClient();

        var codes = await SendMany(client, 4, key: Key, path: "/registration");

        codes.Should().HaveCount(4).And.OnlyContain(c => c == HttpStatusCode.OK,
            "the tenant's own limit is applied by SubmissionRateLimit once the request is resolved to a tenant");
    }

    private static async Task<HttpStatusCode> Redeem(HttpClient client, string? key, string? visitor, string tenant = "site-a")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/site-share");
        request.Headers.Add(IpHeader, ClientIp);
        request.Headers.Add("X-Tenant", tenant);
        if (key is not null)
            request.Headers.Add(RateLimitSetup.RendererHeader, key);
        if (visitor is not null)
            request.Headers.TryAddWithoutValidation(RateLimitSetup.VisitorIpHeader, visitor);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static IConfiguration WithSiteShareLimitOfTwo() =>
        WithRenderer(("SiteShare:PermitLimit", "2"), ("Global:PermitLimit", "100"));

    [Fact]
    public async Task Two_visitors_behind_the_renderer_key_are_throttled_separately()
    {
        using var host = await StartHost(WithSiteShareLimitOfTwo());
        var client = host.GetTestClient();

        var first = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
            first.Add(await Redeem(client, Key, "198.51.100.1"));
        first.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests);

        (await Redeem(client, Key, "198.51.100.2")).Should().Be(HttpStatusCode.OK,
            "a second visitor behind the same renderer IP has its own bucket");
        (await Redeem(client, Key, "2001:db8::2")).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_visitor_header_without_the_renderer_key_is_ignored()
    {
        using var host = await StartHost(WithSiteShareLimitOfTwo());
        var client = host.GetTestClient();

        (await Redeem(client, Key + "x", "198.51.100.1")).Should().Be(HttpStatusCode.OK);
        (await Redeem(client, null, "198.51.100.2")).Should().Be(HttpStatusCode.OK);
        (await Redeem(client, Key + "x", "198.51.100.3")).Should().Be(HttpStatusCode.TooManyRequests,
            "without the key every request is counted against the socket IP, whatever visitor it names");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("10.1")]
    public async Task A_visitor_header_that_is_not_a_full_ip_literal_is_ignored(string visitor)
    {
        using var host = await StartHost(WithSiteShareLimitOfTwo());
        var client = host.GetTestClient();

        (await Redeem(client, Key, null)).Should().Be(HttpStatusCode.OK);
        (await Redeem(client, Key, null)).Should().Be(HttpStatusCode.OK);
        (await Redeem(client, Key, visitor)).Should().Be(HttpStatusCode.TooManyRequests,
            "an unparseable visitor falls back to the socket IP, whose bucket is spent");
    }

    [Fact]
    public async Task The_site_share_bucket_is_per_tenant()
    {
        using var host = await StartHost(WithSiteShareLimitOfTwo());
        var client = host.GetTestClient();

        (await Redeem(client, null, null, "site-a")).Should().Be(HttpStatusCode.OK);
        (await Redeem(client, null, null, "site-a")).Should().Be(HttpStatusCode.OK);
        (await Redeem(client, null, null, "site-a")).Should().Be(HttpStatusCode.TooManyRequests);
        (await Redeem(client, null, null, "site-b")).Should().Be(HttpStatusCode.OK);
    }

    private static async Task<HttpStatusCode> SignIn(HttpClient client, string? key, string? visitor)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/auth");
        request.Headers.Add(IpHeader, ClientIp);
        if (key is not null)
            request.Headers.Add(RateLimitSetup.RendererHeader, key);
        if (visitor is not null)
            request.Headers.TryAddWithoutValidation(RateLimitSetup.VisitorIpHeader, visitor);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static IConfiguration WithAuthLimitOfTwo(params (string Key, string Value)[] extra) =>
        WithRenderer(new[] { ("Auth:PermitLimit", "2") }.Concat(extra).ToArray());

    [Fact]
    public async Task Two_visitors_behind_the_renderer_key_get_their_own_sign_in_buckets()
    {
        using var host = await StartHost(WithAuthLimitOfTwo());
        var client = host.GetTestClient();

        var first = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
            first.Add(await SignIn(client, Key, "198.51.100.1"));
        first.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests);

        (await SignIn(client, Key, "198.51.100.2")).Should().Be(HttpStatusCode.OK,
            "a second visitor behind the same renderer address has its own bucket");
        (await SignIn(client, Key, null)).Should().Be(HttpStatusCode.OK,
            "a keyed request that names no visitor is counted against the socket IP, which is unspent");
    }

    [Fact]
    public async Task The_renderer_ceiling_refuses_sign_ins_past_its_limit_whatever_the_visitor()
    {
        using var host = await StartHost(WithAuthLimitOfTwo(("Auth:Renderer:PermitLimit", "3")));
        var client = host.GetTestClient();

        var codes = new List<HttpStatusCode>();
        for (var i = 1; i <= 4; i++)
            codes.Add(await SignIn(client, Key, $"198.51.100.{i}"));

        codes.Should().Equal(
            new[] { HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests },
            "the fourth invented visitor has a fresh bucket, and the renderer's ceiling of three is spent");
        (await SignIn(client, null, null)).Should().Be(HttpStatusCode.OK,
            "a request without the key is counted by its socket IP and is not held by the renderer ceiling");
    }

    [Fact]
    public async Task One_visitors_refused_retries_do_not_use_up_the_renderer_ceiling()
    {
        // The middleware tries the global limiter and then the route's, and tries both a second time
        // when the route's refuses. A refused request therefore costs two permits of the global
        // renderer bucket, so that bucket is made large enough not to be what refuses here.
        using var host = await StartHost(WithAuthLimitOfTwo(("Auth:Renderer:PermitLimit", "3"), ("Renderer:PermitLimit", "100")));
        var client = host.GetTestClient();

        var retries = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
            retries.Add(await SignIn(client, Key, "198.51.100.1"));
        retries.Should().Equal(new[]
        {
            HttpStatusCode.OK, HttpStatusCode.OK,
            HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests,
            HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests,
        });

        (await SignIn(client, Key, "198.51.100.2")).Should().Be(HttpStatusCode.OK,
            "four refused retries did not spend the ceiling, so one permit of three is still left");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_no_ceiling_every_visitor_within_their_own_limit_is_let_through(bool ceilingSetToZero)
    {
        // 60 visitors twice each is 120 sign-ins, past the 100 the shared ceiling used to hold them to.
        // The global renderer bucket is raised so it is not what would refuse here.
        var ceiling = ceilingSetToZero ? "0" : null;
        var extra = new List<(string Key, string Value)> { ("Renderer:PermitLimit", "1000") };
        if (ceiling is not null)
            extra.Add(("Auth:Renderer:PermitLimit", ceiling));
        using var host = await StartHost(WithAuthLimitOfTwo(extra.ToArray()));
        var client = host.GetTestClient();

        var codes = new List<HttpStatusCode>();
        for (var visitor = 1; visitor <= 60; visitor++)
        {
            codes.Add(await SignIn(client, Key, $"198.51.100.{visitor}"));
            codes.Add(await SignIn(client, Key, $"198.51.100.{visitor}"));
        }

        codes.Should().HaveCount(120);
        codes.Should().OnlyContain(c => c == HttpStatusCode.OK, "each visitor spent two of their own two, and nothing is shared");
    }

    [Fact]
    public async Task With_no_ceiling_a_visitor_past_their_own_limit_is_still_refused_and_others_are_not()
    {
        using var host = await StartHost(WithAuthLimitOfTwo(("Renderer:PermitLimit", "1000")));
        var client = host.GetTestClient();

        (await SignIn(client, Key, "198.51.100.1")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, "198.51.100.1")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, "198.51.100.1")).Should().Be(HttpStatusCode.TooManyRequests,
            "dropping the ceiling does not loosen a visitor's own bucket");
        (await SignIn(client, Key, "198.51.100.2")).Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_visitor_header_without_a_valid_key_is_counted_by_socket_ip_for_sign_in(bool wrongKey)
    {
        using var host = await StartHost(WithAuthLimitOfTwo());
        var client = host.GetTestClient();
        var key = wrongKey ? Key + "x" : null;

        (await SignIn(client, key, "198.51.100.1")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, key, "198.51.100.2")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, key, "198.51.100.3")).Should().Be(HttpStatusCode.TooManyRequests,
            "without the key every request is counted against the socket IP, whatever visitor it names");
    }

    [Fact]
    public async Task A_visitor_header_with_no_renderer_key_configured_is_ignored_for_sign_in()
    {
        using var host = await StartHost(Config(("Auth:PermitLimit", "2")));
        var client = host.GetTestClient();

        (await SignIn(client, Key, "198.51.100.1")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, "198.51.100.2")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, "198.51.100.3")).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Visitors_in_one_ipv6_64_share_a_sign_in_bucket()
    {
        using var host = await StartHost(WithAuthLimitOfTwo());
        var client = host.GetTestClient();

        (await SignIn(client, Key, "2001:db8:1:2::1")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, "2001:db8:1:2::2")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, "2001:db8:1:2:ffff::3")).Should().Be(HttpStatusCode.TooManyRequests,
            "one subscriber holds a whole /64, so rotating inside it does not buy a new bucket");
        (await SignIn(client, Key, "2001:db8:1:3::1")).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_keyed_request_that_names_no_visitor_is_counted_against_the_socket_ip_under_the_default_auth_limit()
    {
        using var host = await StartHost(WithRenderer());
        var client = host.GetTestClient();

        var keyed = await SendMany(client, 6, key: Key, path: "/auth");
        keyed.Should().Equal(
            HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK,
            HttpStatusCode.TooManyRequests);
    }

    internal sealed class GateCalls
    {
        public List<barakoCMS.Infrastructure.DeviceContext> Trusted { get; } = [];
        public List<barakoCMS.Infrastructure.DeviceContext> Evaluated { get; } = [];
    }

    internal sealed class RecordingGate(GateCalls calls) : barakoCMS.Core.Interfaces.IDeviceGate
    {
        public Task<IReadOnlyList<System.Security.Claims.Claim>> TrustOnOtpAsync(
            barakoCMS.Models.User user, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct)
        {
            calls.Trusted.Add(device);
            return Task.FromResult<IReadOnlyList<System.Security.Claims.Claim>>([new("did", "device-1")]);
        }

        public Task<barakoCMS.Core.Interfaces.DeviceGateResult> EvaluatePasswordAsync(
            barakoCMS.Models.User user, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct)
        {
            calls.Evaluated.Add(device);
            return Task.FromResult(barakoCMS.Core.Interfaces.DeviceGateResult.Allowed);
        }
    }

    private const string ConnectionIp = "10.0.0.5";

    private static readonly barakoCMS.Infrastructure.DeviceContext RenderersOwnDevice =
        new("renderer-agent", ConnectionIp, null, "a browser");

    /// <summary>How a module may register its gate: as an instance, as a type, or with a factory.</summary>
    public static TheoryData<string> Registrations => new() { "instance", "type", "factory" };

    private static ServiceCollection ServicesWithModuleGate(string registration, GateCalls calls, string? configuredKey = Key)
    {
        var services = new ServiceCollection();
        services.AddSingleton(calls);
        switch (registration)
        {
            case "instance": services.AddSingleton<barakoCMS.Core.Interfaces.IDeviceGate>(new RecordingGate(calls)); break;
            case "type": services.AddScoped<barakoCMS.Core.Interfaces.IDeviceGate, RecordingGate>(); break;
            default: services.AddScoped<barakoCMS.Core.Interfaces.IDeviceGate>(sp => new RecordingGate(calls)); break;
        }

        services.AddSingleton<IConfiguration>(configuredKey is null ? Config() : WithRenderer());
        return services;
    }

    private static IServiceProvider SignInScope(IServiceCollection services, string? key, params string[] visitors)
    {
        var http = new DefaultHttpContext();
        if (key is not null)
            http.Request.Headers[RateLimitSetup.RendererHeader] = key;
        if (visitors.Length > 0)
            http.Request.Headers[RateLimitSetup.VisitorIpHeader] = visitors;
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = http });
        barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.Add(services);
        return services.BuildServiceProvider().CreateScope().ServiceProvider;
    }

    private static async Task<(IReadOnlyList<System.Security.Claims.Claim> Claims, GateCalls Calls)> SignInThroughGate(
        string registration, string? key, string? configuredKey = Key, params string[] visitors)
    {
        var calls = new GateCalls();
        var gate = SignInScope(ServicesWithModuleGate(registration, calls, configuredKey), key, visitors)
            .GetRequiredService<barakoCMS.Core.Interfaces.IDeviceGate>();
        var user = new barakoCMS.Models.User { Id = Guid.NewGuid() };
        await gate.EvaluatePasswordAsync(user, RenderersOwnDevice, CancellationToken.None);
        return (await gate.TrustOnOtpAsync(user, RenderersOwnDevice, CancellationToken.None), calls);
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task A_renderer_visitor_is_judged_and_remembered_as_its_own_device(string registration)
    {
        var (claims, calls) = await SignInThroughGate(registration, Key, Key, "198.51.100.1");

        calls.Trusted.Should().ContainSingle().Which.IpAddress.Should().Be("198.51.100.1",
            "the connection the CMS sees is the renderer's, so trust is recorded for the visitor's address");
        calls.Evaluated.Should().ContainSingle().Which.IpAddress.Should().Be("198.51.100.1",
            "the password check judges the same device that trust records");
        calls.Trusted[0].UserAgent.Should().Be(RenderersOwnDevice.UserAgent);
        claims.Should().ContainSingle(c => c.Type == "did");
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task A_renderer_sign_in_never_matches_trust_recorded_for_the_renderers_own_address(string registration)
    {
        var (_, calls) = await SignInThroughGate(registration, Key, Key, "198.51.100.1");

        calls.Evaluated.Concat(calls.Trusted).Should().NotBeEmpty().And.OnlyContain(d => d.IpAddress != ConnectionIp);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-an-ip")]
    [InlineData("198.51.100.1:443")]
    public async Task A_renderer_that_names_no_valid_visitor_records_no_trust_and_is_judged_as_a_device_nothing_matches(string? visitor)
    {
        var (claims, calls) = await SignInThroughGate("instance", Key, Key, visitor is null ? Array.Empty<string>() : new[] { visitor });

        calls.Trusted.Should().BeEmpty("the key says the caller is the renderer, and its own address is never trusted");
        claims.Should().BeEmpty();
        var judged = calls.Evaluated.Should().ContainSingle().Subject;
        judged.IpAddress.Should().Be(barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.NoVisitorAddress);
        judged.IpAddress.Should().NotBe(ConnectionIp);
        judged.DeviceId.Should().NotBeNullOrEmpty().And.NotBe(RenderersOwnDevice.DeviceId);
    }

    [Fact]
    public async Task A_renderer_that_names_two_visitors_records_no_trust()
    {
        var (_, calls) = await SignInThroughGate("instance", Key, Key, "198.51.100.1", "198.51.100.2");

        calls.Trusted.Should().BeEmpty();
        calls.Evaluated.Should().ContainSingle().Which.IpAddress.Should().NotBe(ConnectionIp);
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData(null)]
    public async Task A_sign_in_that_only_claims_to_be_a_renderer_is_judged_and_trusted_as_a_direct_one(string? key)
    {
        var (claims, calls) = await SignInThroughGate("instance", key, Key, "198.51.100.1");

        calls.Trusted.Should().ContainSingle().Which.Should().Be(RenderersOwnDevice, "a visitor header means nothing without the key");
        calls.Evaluated.Should().ContainSingle().Which.Should().Be(RenderersOwnDevice);
        claims.Should().ContainSingle(c => c.Type == "did");
    }

    [Fact]
    public async Task A_direct_sign_in_is_judged_and_trusted_as_the_connection_it_came_from()
    {
        var (claims, calls) = await SignInThroughGate("instance", null, Key);

        calls.Trusted.Should().ContainSingle().Which.Should().Be(RenderersOwnDevice);
        calls.Evaluated.Should().ContainSingle().Which.Should().Be(RenderersOwnDevice);
        claims.Should().ContainSingle(c => c.Type == "did");
    }

    [Fact]
    public async Task A_renderer_key_in_a_request_is_ignored_when_no_renderer_key_is_configured()
    {
        var (_, calls) = await SignInThroughGate("instance", Key, configuredKey: null, "198.51.100.1");

        calls.Trusted.Should().ContainSingle().Which.Should().Be(RenderersOwnDevice);
        calls.Evaluated.Should().ContainSingle().Which.Should().Be(RenderersOwnDevice);
    }

    [Fact]
    public void Registering_the_gate_wrapper_twice_wraps_the_module_gate_once()
    {
        var services = ServicesWithModuleGate("instance", new GateCalls());
        barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.Add(services);
        barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.Add(services);

        services.Count(d => d.IsKeyedService && d.ServiceType == typeof(barakoCMS.Core.Interfaces.IDeviceGate)).Should().Be(1);
        services.Count(d => !d.IsKeyedService && d.ServiceType == typeof(barakoCMS.Core.Interfaces.IDeviceGate)).Should().Be(1);
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public void The_wrapper_keeps_the_lifetime_the_module_gave_its_gate(ServiceLifetime lifetime)
    {
        IServiceCollection services = new ServiceCollection();
        services.Add(new ServiceDescriptor(
            typeof(barakoCMS.Core.Interfaces.IDeviceGate), typeof(barakoCMS.Core.Interfaces.NoopDeviceGate), lifetime));
        barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.Add(services);

        services.Single(d => !d.IsKeyedService && d.ServiceType == typeof(barakoCMS.Core.Interfaces.IDeviceGate))
            .Lifetime.Should().Be(lifetime);
    }

    private static async Task StartBackstop(IServiceCollection services)
    {
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor());
        using var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<barakoCMS.Infrastructure.Security.RendererDeviceGateBackstop>())
            await hosted.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_host_with_a_renderer_key_refuses_to_start_when_something_replaced_the_wrapped_gate()
    {
        var services = ServicesWithModuleGate("instance", new GateCalls());
        barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.Add(services);
        services.AddScoped<barakoCMS.Core.Interfaces.IDeviceGate, barakoCMS.Core.Interfaces.NoopDeviceGate>();

        var start = () => StartBackstop(services);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("IDeviceGate");
    }

    [Fact]
    public async Task A_host_without_a_renderer_key_starts_whatever_the_gate_is()
    {
        var services = ServicesWithModuleGate("instance", new GateCalls(), configuredKey: null);
        barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.Add(services);
        services.AddScoped<barakoCMS.Core.Interfaces.IDeviceGate, barakoCMS.Core.Interfaces.NoopDeviceGate>();

        await StartBackstop(services);
    }

    [Fact]
    public async Task A_host_with_a_renderer_key_starts_when_the_gate_is_wrapped()
    {
        var services = ServicesWithModuleGate("instance", new GateCalls());
        barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.Add(services);

        await StartBackstop(services);
    }

    private static UnderCeilingLimiter UnderCeiling(out FixedWindowRateLimiter own, out FixedWindowRateLimiter ceiling, int ownPermits = 2, int ceilingPermits = 1)
    {
        own = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = ownPermits, Window = TimeSpan.FromMilliseconds(100), AutoReplenishment = false,
        });
        ceiling = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = ceilingPermits, Window = TimeSpan.FromMilliseconds(100), AutoReplenishment = false,
        });
        return new UnderCeilingLimiter(own, ceiling);
    }

    [Fact]
    public async Task A_visitor_refused_by_the_ceiling_spends_nothing_from_its_own_bucket_on_either_call_the_middleware_makes()
    {
        var limiter = UnderCeiling(out var own, out var ceiling);
        using var spent = ceiling.AttemptAcquire(1);

        // The middleware calls AttemptAcquire and, when it fails, AcquireAsync on the same limiter.
        using var attempt = limiter.AttemptAcquire(1);
        using var queued = await limiter.AcquireAsync(1);

        attempt.IsAcquired.Should().BeFalse();
        queued.IsAcquired.Should().BeFalse();
        own.GetStatistics()!.CurrentAvailablePermits.Should().Be(2, "a refusal by the ceiling must not cost the visitor a permit");
    }

    [Fact]
    public async Task A_visitor_whose_ceiling_has_room_again_still_has_its_full_bucket()
    {
        var limiter = UnderCeiling(out var own, out var ceiling);
        using (ceiling.AttemptAcquire(1))
        {
            using var refused = limiter.AttemptAcquire(1);
            refused.IsAcquired.Should().BeFalse();
        }

        await Task.Delay(200, TestContext.Current.CancellationToken);
        ceiling.TryReplenish().Should().BeTrue();

        using var first = limiter.AttemptAcquire(1);
        first.IsAcquired.Should().BeTrue("the permit the ceiling refused was never taken from the visitor");
        own.GetStatistics()!.CurrentAvailablePermits.Should().Be(1);
    }

    [Fact]
    public async Task A_visitors_bucket_is_replenished_by_the_partitioned_limiter_and_not_by_a_timer_of_its_own()
    {
        var window = new RateLimitWindow(1, 1, 0);
        using var ceiling = new FixedWindowRateLimiter(RateLimitSetup.Options(new RateLimitWindow(100, 900, 0)));
        var context = new DefaultHttpContext();
        context.Request.Headers[RateLimitSetup.RendererHeader] = Key;
        context.Request.Headers[RateLimitSetup.VisitorIpHeader] = "198.51.100.1";
        var partition = RateLimitSetup.AuthPartition(context, window, RateLimitSetup.Hash(Key), ceiling);
        using var limiter = partition.Factory(partition.PartitionKey);

        using (limiter.AttemptAcquire(1)) { }
        await Task.Delay(1300, TestContext.Current.CancellationToken);

        var replenishing = limiter.Should().BeAssignableTo<ReplenishingRateLimiter>().Subject;
        replenishing.IsAutoReplenishing.Should().BeFalse("the partitioned limiter replenishes it with the rest");
        using (var stale = limiter.AttemptAcquire(1))
            stale.IsAcquired.Should().BeFalse("nothing replenished it, so no timer of its own is running");
        replenishing.TryReplenish().Should().BeTrue();
        using var fresh = limiter.AttemptAcquire(1);
        fresh.IsAcquired.Should().BeTrue();
    }

    [Fact]
    public async Task A_visitors_sign_in_bucket_comes_back_after_its_window_in_a_running_host()
    {
        using var host = await StartHost(WithRenderer(("Auth:PermitLimit", "1"), ("Auth:WindowSeconds", "1")));
        var client = host.GetTestClient();

        (await SignIn(client, Key, "198.51.100.1")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, "198.51.100.1")).Should().Be(HttpStatusCode.TooManyRequests);
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        (await SignIn(client, Key, "198.51.100.1")).Should().Be(HttpStatusCode.OK);
    }

    private static async Task<HttpStatusCode> SignInNamingVisitors(HttpClient client, string key, params string[] visitors)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/auth");
        request.Headers.Add(IpHeader, ClientIp);
        request.Headers.Add(RateLimitSetup.RendererHeader, key);
        request.Headers.TryAddWithoutValidation(RateLimitSetup.VisitorIpHeader, visitors);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task An_ipv4_mapped_ipv6_visitor_shares_the_bucket_of_its_ipv4_address_for_sign_in()
    {
        using var host = await StartHost(WithAuthLimitOfTwo());
        var client = host.GetTestClient();

        (await SignIn(client, Key, "::ffff:198.51.100.1")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, "::ffff:198.51.100.1")).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, "198.51.100.1")).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("198.51.100.1:443")]
    [InlineData("1")]
    public async Task A_visitor_with_a_port_or_shorthand_is_counted_against_the_socket_ip_for_sign_in(string visitor)
    {
        using var host = await StartHost(WithAuthLimitOfTwo());
        var client = host.GetTestClient();

        (await SignIn(client, Key, null)).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, null)).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, visitor)).Should().Be(HttpStatusCode.TooManyRequests,
            "a value that is not an address falls back to the socket IP, whose bucket is spent");
    }

    [Fact]
    public async Task Two_visitor_headers_are_counted_against_the_socket_ip_for_sign_in()
    {
        using var host = await StartHost(WithAuthLimitOfTwo());
        var client = host.GetTestClient();

        (await SignIn(client, Key, null)).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, null)).Should().Be(HttpStatusCode.OK);
        (await SignInNamingVisitors(client, Key, "198.51.100.1", "198.51.100.2")).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task An_over_long_visitor_value_is_counted_against_the_socket_ip_for_sign_in()
    {
        using var host = await StartHost(WithAuthLimitOfTwo());
        var client = host.GetTestClient();

        (await SignIn(client, Key, null)).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, null)).Should().Be(HttpStatusCode.OK);
        (await SignIn(client, Key, new string('a', 46))).Should().Be(HttpStatusCode.TooManyRequests);
    }
}

/// <summary>The full host builds its limiter from the <c>RateLimiting</c> section.</summary>
[Collection("Integration2")]
public class RateLimitWiringTests
{
    private const string Key = "renderer-key-for-wiring-0123456789abcdef";
    private const string Ip = "203.0.113.230";
    // A fixed branch that always answers 200 and sits behind the rate limiter. See CorsTests.
    private const string Route = "/health/build";

    private readonly IntegrationTestFixture _fixture;

    public RateLimitWiringTests(IntegrationTestFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task The_host_applies_the_configured_global_limit_and_the_renderer_partition()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?>
        {
            ["RateLimiting:Global:PermitLimit"] = "3",
            ["RateLimiting:Global:QueueLimit"] = "0",
            ["RateLimiting:Renderer:Key"] = Key,
        });
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, Ip);
        var ct = TestContext.Current.CancellationToken;

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            using var response = await client.GetAsync(Route, ct);
            codes.Add(response.StatusCode);
        }
        codes.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests);

        using var keyed = new HttpRequestMessage(HttpMethod.Get, Route);
        keyed.Headers.Add(RateLimitSetup.RendererHeader, Key);
        using var keyedResponse = await client.SendAsync(keyed, ct);
        keyedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void The_host_hands_every_sign_in_path_the_renderer_aware_device_gate()
    {
        using var scope = _fixture.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<barakoCMS.Core.Interfaces.IDeviceGate>()
            .Should().BeOfType<barakoCMS.Infrastructure.Security.RendererAwareDeviceGate>();
    }

    private async Task<(IReadOnlyList<System.Security.Claims.Claim> Claims, RateLimitSetupTests.GateCalls Calls)> SignInOnHostWithKey(
        string? key, string? visitor)
    {
        var calls = new RateLimitSetupTests.GateCalls();
        var host = _fixture.WithSettings(new Dictionary<string, string?> { ["RateLimiting:Renderer:Key"] = Key })
            .WithWebHostBuilder(b => b.ConfigureTestServices(s =>
                s.AddKeyedSingleton<barakoCMS.Core.Interfaces.IDeviceGate>(
                    barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.InnerKey, new RateLimitSetupTests.RecordingGate(calls))));
        using var scope = host.Services.CreateScope();
        var http = new DefaultHttpContext();
        if (key is not null)
            http.Request.Headers[RateLimitSetup.RendererHeader] = key;
        if (visitor is not null)
            http.Request.Headers[RateLimitSetup.VisitorIpHeader] = visitor;
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = http;

        var gate = scope.ServiceProvider.GetRequiredService<barakoCMS.Core.Interfaces.IDeviceGate>();
        var user = new barakoCMS.Models.User { Id = Guid.NewGuid() };
        var device = new barakoCMS.Infrastructure.DeviceContext("renderer-agent", "10.0.0.5", null, "a browser");
        await gate.EvaluatePasswordAsync(user, device, TestContext.Current.CancellationToken);
        return (await gate.TrustOnOtpAsync(user, device, TestContext.Current.CancellationToken), calls);
    }

    [Fact]
    public async Task A_renderer_key_set_through_the_hosts_settings_makes_a_sign_in_be_judged_as_its_visitor()
    {
        var (_, calls) = await SignInOnHostWithKey(Key, "198.51.100.9");

        calls.Trusted.Should().ContainSingle().Which.IpAddress.Should().Be("198.51.100.9");
        calls.Evaluated.Should().ContainSingle().Which.IpAddress.Should().Be("198.51.100.9");
    }

    [Fact]
    public async Task A_renderer_key_set_through_the_hosts_settings_records_no_trust_when_no_visitor_is_named()
    {
        var (claims, calls) = await SignInOnHostWithKey(Key, null);

        calls.Trusted.Should().BeEmpty();
        claims.Should().BeEmpty();
        calls.Evaluated.Should().ContainSingle().Which.IpAddress.Should().NotBe("10.0.0.5");
    }

    [Fact]
    public async Task A_sign_in_with_a_wrong_key_on_that_host_is_a_direct_one()
    {
        var (_, calls) = await SignInOnHostWithKey(Key + "x", "198.51.100.9");

        calls.Trusted.Should().ContainSingle().Which.IpAddress.Should().Be("10.0.0.5");
    }

    [Fact]
    public async Task Six_refreshes_without_a_cookie_do_not_lock_out_a_sign_in_from_the_same_address()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?>());
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, "203.0.113.231");
        var ct = TestContext.Current.CancellationToken;

        var refreshes = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            using var refresh = await client.PostAsJsonAsync("/api/auth/refresh", new { }, ct);
            refreshes.Add(refresh.StatusCode);
        }
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login", new { Username = "nobody-1192", Password = "wrong-password" }, ct);

        refreshes.Should().HaveCount(6);
        refreshes.Should().OnlyContain(c => c == HttpStatusCode.Unauthorized);
        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a refresh is not counted against the sign-in limit");
    }
}
