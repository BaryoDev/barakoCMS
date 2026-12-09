using System.Net;
using System.Net.Http.Json;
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
        settings.AuthRenderer.Should().Be(new RateLimitWindow(100, 900, 0));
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
    [InlineData("Auth:Renderer:PermitLimit", "0")]
    [InlineData("Auth:Renderer:WindowSeconds", "0")]
    [InlineData("Batch:PermitLimit", "0")]
    [InlineData("Registration:WindowSeconds", "0")]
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
    [InlineData("/registration", "Registration")]
    public async Task The_endpoint_policies_still_limit_per_ip_with_a_valid_key(string path, string section)
    {
        using var host = await StartHost(WithRenderer(($"{section}:PermitLimit", "2")));
        var client = host.GetTestClient();

        var keyed = await SendMany(client, 3, key: Key, path: path);
        keyed.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests);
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
    public async Task The_auth_policy_refuses_a_sixth_login_under_its_default_even_with_the_key()
    {
        using var host = await StartHost(WithRenderer());
        var client = host.GetTestClient();

        var keyed = await SendMany(client, 6, key: Key, path: "/auth");
        keyed.Should().Equal(
            HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK,
            HttpStatusCode.TooManyRequests);
    }

    private sealed class RecordingGate : barakoCMS.Core.Interfaces.IDeviceGate
    {
        private static readonly System.Security.Claims.Claim Device = new("did", "device-1");

        public int Trusted { get; private set; }

        public Task<IReadOnlyList<System.Security.Claims.Claim>> TrustOnOtpAsync(
            barakoCMS.Models.User user, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct)
        {
            Trusted++;
            return Task.FromResult<IReadOnlyList<System.Security.Claims.Claim>>([Device]);
        }

        public Task<barakoCMS.Core.Interfaces.DeviceGateResult> EvaluatePasswordAsync(
            barakoCMS.Models.User user, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct) =>
            Task.FromResult(barakoCMS.Core.Interfaces.DeviceGateResult.Allowed);
    }

    /// <summary>The gate a call site resolves, built as the core registers it over a module's gate.</summary>
    private static (barakoCMS.Core.Interfaces.IDeviceGate Gate, RecordingGate Module) ResolveGate(
        string? key, string? visitor, string? configuredKey = Key)
    {
        var module = new RecordingGate();
        var http = new DefaultHttpContext();
        if (key is not null)
            http.Request.Headers[RateLimitSetup.RendererHeader] = key;
        if (visitor is not null)
            http.Request.Headers[RateLimitSetup.VisitorIpHeader] = visitor;

        var services = new ServiceCollection();
        services.AddSingleton<barakoCMS.Core.Interfaces.IDeviceGate>(module);
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = http });
        barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.Add(
            services, configuredKey is null ? Config() : WithRenderer());
        var provider = services.BuildServiceProvider();
        return (provider.CreateScope().ServiceProvider.GetRequiredService<barakoCMS.Core.Interfaces.IDeviceGate>(), module);
    }

    private static Task<IReadOnlyList<System.Security.Claims.Claim>> CompleteSignIn(barakoCMS.Core.Interfaces.IDeviceGate gate) =>
        gate.TrustOnOtpAsync(
            new barakoCMS.Models.User { Id = Guid.NewGuid() },
            new barakoCMS.Infrastructure.DeviceContext("agent", "10.0.0.5", null, "a browser"),
            CancellationToken.None);

    [Fact]
    public async Task A_sign_in_completed_through_the_renderer_records_no_device_trust()
    {
        var (gate, module) = ResolveGate(Key, "198.51.100.1");

        var claims = await CompleteSignIn(gate);

        module.Trusted.Should().Be(0, "the address the CMS sees is the renderer's, not the visitor's");
        claims.Should().BeEmpty("no device was trusted, so the token carries no device claim");
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData(null)]
    public async Task A_sign_in_that_only_claims_to_be_a_renderer_records_device_trust_as_a_direct_one_does(string? key)
    {
        var (gate, module) = ResolveGate(key, "198.51.100.1");

        var claims = await CompleteSignIn(gate);

        module.Trusted.Should().Be(1);
        claims.Should().ContainSingle(c => c.Type == "did");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-an-ip")]
    [InlineData("198.51.100.1, 198.51.100.2")]
    public async Task A_renderer_sign_in_with_no_valid_visitor_records_device_trust_as_a_direct_one_does(string? visitor)
    {
        var (gate, module) = ResolveGate(Key, visitor);

        await CompleteSignIn(gate);

        module.Trusted.Should().Be(1);
    }

    [Fact]
    public async Task A_direct_sign_in_records_device_trust()
    {
        var (gate, module) = ResolveGate(null, null);

        var claims = await CompleteSignIn(gate);

        module.Trusted.Should().Be(1);
        claims.Should().ContainSingle(c => c.Type == "did");
    }

    [Fact]
    public async Task A_renderer_key_in_a_request_is_ignored_when_no_renderer_key_is_configured()
    {
        var (gate, module) = ResolveGate(Key, "198.51.100.1", configuredKey: null);

        await CompleteSignIn(gate);

        module.Trusted.Should().Be(1);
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
