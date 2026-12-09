using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// Registration is counted against the limit of the tenant it lands in, by the address or, behind a
/// renderer, by the visitor, and a tenant with no usable policy keeps the registration limit (#925).
/// </summary>
/// <remarks>
/// These run the real <see cref="SubmissionRateLimit"/> in a small in-memory host with the tenant
/// map a request would read, so a request past a limit costs microseconds and no database.
/// <c>TenantSubmissionPolicyTests</c> proves the full host reads the same policy from a stored tenant.
/// </remarks>
public class SubmissionRateLimitTests
{
    private const string Key = "renderer-key-for-submission-0123456789abc"; // allow-secret
    private const string SocketIp = "203.0.113.20";
    private const string IpHeader = "X-Test-Ip";

    private static IConfiguration Config(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>();
        foreach (var (key, value) in settings)
            values[$"RateLimiting:{key}"] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    /// <summary>A tenant. One that names a limit has Open sign-up unless told otherwise, since a policy applies only to a tenant a registration joins.</summary>
    private static Tenant Stored(string slug, string? rateLimit = null,
        TenantSubmissionPartition partition = TenantSubmissionPartition.Address, TenantStatus status = TenantStatus.Active,
        TenantSignUp? signUp = null)
    {
        var mode = signUp ?? (rateLimit is null ? TenantSignUp.NotSet : TenantSignUp.Open);
        return new Tenant
        {
            Id = Guid.NewGuid(),
            Slug = slug,
            Name = slug,
            Status = status,
            SignUp = mode,
            SignUpRoleId = mode == TenantSignUp.Open ? Guid.NewGuid() : null,
            Submission = new TenantSubmissionPolicy { RateLimit = rateLimit, Partition = partition },
        };
    }

    private static TenantDomainMap MapOf(params Tenant[] tenants) =>
        TenantDomainSource.Build(tenants, [], NullLogger<TenantDomainSource>.Instance);

    private sealed class Domains(TenantDomainMap map) : ITenantDomainSource
    {
        public bool RefuseUnknownHosts => false;
        public Task<TenantDomainMap> GetAsync(CancellationToken ct = default) => Task.FromResult(map);
        public void Invalidate() { }
    }

    private sealed class Captured : ILoggerProvider
    {
        public List<string> Warnings { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Sink(this);
        public void Dispose() { }

        private sealed class Sink(Captured owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                    lock (owner.Warnings) owner.Warnings.Add(formatter(state, exception));
            }
        }
    }

    private static async Task<(IHost Host, Captured Logs)> StartHost(IConfiguration configuration, TenantDomainMap map)
    {
        var logs = new Captured();
        var host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddLogging(b => b.AddProvider(logs));
                    services.AddSingleton(configuration);
                    services.AddSingleton<ITenantDomainSource>(new Domains(map));
                    services.AddScoped<TenantContext>();
                });
                web.Configure(app =>
                {
                    app.Use(async (ctx, next) =>
                    {
                        ctx.Connection.RemoteIpAddress = IPAddress.Parse(
                            ctx.Request.Headers.TryGetValue(IpHeader, out var ip) ? ip.ToString() : SocketIp);
                        await next();
                    });
                    app.UseRouting();
                    app.Use(async (ctx, next) =>
                    {
                        // What the resolution middleware does: the tenant the request names, lowercased.
                        if (ctx.Request.Headers.TryGetValue("X-Tenant", out var slug))
                            ctx.RequestServices.GetRequiredService<TenantContext>().Slug = slug.ToString().ToLowerInvariant();
                        await next();
                    });
                    app.UseMiddleware<SubmissionRateLimit>();
                    app.UseEndpoints(e =>
                    {
                        e.MapPost("/register", () => "ok").RequireRateLimiting(RateLimitSetup.RegistrationPolicy);
                        e.MapPost("/verify", () => "ok").RequireRateLimiting(RateLimitSetup.RegistrationVerifyPolicy);
                    });
                });
            })
            .StartAsync();
        return (host, logs);
    }

    private static async Task<HttpStatusCode> Register(
        HttpClient client, string? tenant = null, string? ip = null, string? key = null, string? visitor = null, string path = "/register")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add(IpHeader, ip ?? SocketIp);
        if (tenant is not null)
            request.Headers.Add("X-Tenant", tenant);
        if (key is not null)
            request.Headers.Add(RateLimitSetup.RendererHeader, key);
        if (visitor is not null)
            request.Headers.TryAddWithoutValidation(RateLimitSetup.VisitorIpHeader, visitor);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<List<HttpStatusCode>> Many(int count, Func<Task<HttpStatusCode>> send)
    {
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < count; i++)
            codes.Add(await send());
        return codes;
    }

    private const HttpStatusCode Ok = HttpStatusCode.OK;
    private const HttpStatusCode Refused = HttpStatusCode.TooManyRequests;

    [Fact]
    public async Task A_tenant_with_no_policy_keeps_the_registration_limit_per_address()
    {
        var (host, _) = await StartHost(Config(("Registration:PermitLimit", "2")), MapOf(Stored("plain")));
        using var running = host;
        var client = host.GetTestClient();

        (await Many(3, () => Register(client, "plain"))).Should().Equal(Ok, Ok, Refused);
        (await Many(3, () => Register(client, ip: "203.0.113.50"))).Should().BeEquivalentTo(new[] { Ok, Ok, Refused }, o => o.WithStrictOrdering(), "the default tenant is counted the same way");
        (await Register(client, "plain", ip: "203.0.113.99")).Should().Be(Ok, "another address has its own bucket");
    }

    [Fact]
    public async Task A_tenant_with_its_own_policy_is_limited_by_it_while_another_tenant_keeps_the_default()
    {
        var config = Config(("Registration:PermitLimit", "3"),
            ("Policies:strict:PermitLimit", "1"), ("Policies:strict:WindowSeconds", "3600"),
            ("Policies:roomy:PermitLimit", "6"), ("Policies:roomy:WindowSeconds", "3600"));
        var map = MapOf(Stored("strict-shop", "strict"), Stored("roomy-shop", "roomy"), Stored("plain"));
        var (host, _) = await StartHost(config, map);
        using var running = host;
        var client = host.GetTestClient();

        (await Many(2, () => Register(client, "strict-shop", ip: "203.0.113.31"))).Should().BeEquivalentTo(new[] { Ok, Refused }, o => o.WithStrictOrdering(), "the tenant's policy allows one");
        (await Many(4, () => Register(client, "plain", ip: "203.0.113.31"))).Should().BeEquivalentTo(new[] { Ok, Ok, Ok, Refused }, o => o.WithStrictOrdering(), "another tenant keeps the default of three");
        (await Many(6, () => Register(client, "roomy-shop", ip: "203.0.113.31"))).Should().HaveCount(6).And.OnlyContain(c => c == Ok, "a policy may allow more than the default");
        (await Register(client, "roomy-shop", ip: "203.0.113.31")).Should().Be(Refused);
    }

    [Fact]
    public async Task Two_tenants_that_name_one_policy_do_not_share_a_bucket()
    {
        var config = Config(("Policies:shared:PermitLimit", "1"), ("Policies:shared:WindowSeconds", "3600"));
        var (host, _) = await StartHost(config, MapOf(Stored("first", "shared"), Stored("second", "shared")));
        using var running = host;
        var client = host.GetTestClient();

        (await Register(client, "first")).Should().Be(Ok);
        (await Register(client, "first")).Should().Be(Refused);
        (await Register(client, "second")).Should().Be(Ok, "the bucket is the tenant's and the policy's, not the policy's alone");
    }

    [Fact]
    public async Task Two_visitors_behind_a_renderer_are_limited_separately()
    {
        var config = Config(("Renderer:Key", Key), ("Policies:signups:PermitLimit", "2"), ("Policies:signups:WindowSeconds", "3600"));
        var (host, _) = await StartHost(config, MapOf(Stored("shop", "signups")));
        using var running = host;
        var client = host.GetTestClient();

        (await Many(3, () => Register(client, "shop", key: Key, visitor: "198.51.100.1"))).Should().Equal(Ok, Ok, Refused);
        (await Many(2, () => Register(client, "shop", key: Key, visitor: "198.51.100.2")))
            .Should().BeEquivalentTo(new[] { Ok, Ok }, o => o.WithStrictOrdering(), "the second visitor has a bucket of its own, not the renderer's socket bucket");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("a-key-that-is-not-the-renderers-0123456789")] // allow-secret
    public async Task The_same_visitors_without_the_renderer_key_share_the_socket_bucket(string? key)
    {
        var config = Config(("Renderer:Key", Key), ("Policies:signups:PermitLimit", "2"), ("Policies:signups:WindowSeconds", "3600"));
        var (host, _) = await StartHost(config, MapOf(Stored("shop", "signups")));
        using var running = host;
        var client = host.GetTestClient();

        (await Register(client, "shop", key: key, visitor: "198.51.100.1")).Should().Be(Ok);
        (await Register(client, "shop", key: key, visitor: "198.51.100.2")).Should().Be(Ok);
        (await Register(client, "shop", key: key, visitor: "198.51.100.3"))
            .Should().Be(Refused, "a caller without the key cannot pick its own bucket by changing the header");
    }

    [Fact]
    public async Task A_renderer_that_names_no_visitor_is_counted_by_its_own_address()
    {
        var config = Config(("Renderer:Key", Key), ("Policies:signups:PermitLimit", "2"), ("Policies:signups:WindowSeconds", "3600"));
        var (host, _) = await StartHost(config, MapOf(Stored("shop", "signups")));
        using var running = host;
        var client = host.GetTestClient();

        (await Many(3, () => Register(client, "shop", key: Key))).Should().Equal(Ok, Ok, Refused);
        (await Many(3, () => Register(client, "shop", key: Key, visitor: "not an address"))).Should().HaveCount(3).And.OnlyContain(c => c == Refused);
    }

    [Fact]
    public async Task A_tenant_with_no_policy_counts_a_renderers_visitors_by_the_renderers_address_as_before()
    {
        var config = Config(("Renderer:Key", Key), ("Registration:PermitLimit", "2"));
        var (host, _) = await StartHost(config, MapOf(Stored("plain")));
        using var running = host;
        var client = host.GetTestClient();

        (await Register(client, "plain", key: Key, visitor: "198.51.100.1")).Should().Be(Ok);
        (await Register(client, "plain", key: Key, visitor: "198.51.100.2")).Should().Be(Ok);
        (await Register(client, "plain", key: Key, visitor: "198.51.100.3"))
            .Should().Be(Refused, "a leaked key must not buy accounts, so no policy means no per visitor counting");
    }

    [Fact]
    public async Task The_renderer_ceiling_holds_made_up_visitors_and_a_visitor_over_its_own_limit_does_not_use_it()
    {
        var config = Config(("Renderer:Key", Key), ("Registration:Renderer:PermitLimit", "3"),
            ("Policies:signups:PermitLimit", "2"), ("Policies:signups:WindowSeconds", "3600"));
        var (host, _) = await StartHost(config, MapOf(Stored("shop", "signups")));
        using var running = host;
        var client = host.GetTestClient();

        (await Many(5, () => Register(client, "shop", key: Key, visitor: "198.51.100.1"))).Should().Equal(Ok, Ok, Refused, Refused, Refused);
        (await Register(client, "shop", key: Key, visitor: "198.51.100.2")).Should().Be(Ok, "the first visitor's refused retries took nothing from the ceiling");
        (await Register(client, "shop", key: Key, visitor: "198.51.100.3")).Should().Be(Refused, "three registrations used the tenant's ceiling");
    }

    [Fact]
    public async Task A_visitor_refused_by_the_ceiling_leaves_its_own_bucket_untouched()
    {
        // A short ceiling window, so the ceiling can refill while the visitor's own bucket (an hour) does not.
        var config = Config(("Renderer:Key", Key), ("Registration:Renderer:PermitLimit", "2"), ("Registration:Renderer:WindowSeconds", "2"),
            ("Policies:signups:PermitLimit", "2"), ("Policies:signups:WindowSeconds", "3600"));
        var (host, _) = await StartHost(config, MapOf(Stored("shop", "signups")));
        using var running = host;
        var client = host.GetTestClient();

        (await Register(client, "shop", key: Key, visitor: "198.51.100.1")).Should().Be(Ok);
        (await Register(client, "shop", key: Key, visitor: "198.51.100.2")).Should().Be(Ok);
        (await Register(client, "shop", key: Key, visitor: "198.51.100.2")).Should().Be(Refused, "the tenant's ceiling of two is used up");

        await Task.Delay(TimeSpan.FromSeconds(5));

        (await Register(client, "shop", key: Key, visitor: "198.51.100.2"))
            .Should().Be(Ok, "the refused request took nothing from the visitor's own bucket, so this is its second of two");
        (await Register(client, "shop", key: Key, visitor: "198.51.100.2")).Should().Be(Refused, "the visitor's own limit of two is spent now");
    }

    [Theory]
    [InlineData(TenantSignUp.NotSet)]
    [InlineData(TenantSignUp.InviteOnly)]
    [InlineData(TenantSignUp.Closed)]
    public async Task A_tenants_policy_is_not_applied_to_a_registration_that_does_not_join_it(TenantSignUp signUp)
    {
        var config = Config(("Registration:PermitLimit", "2"), ("Policies:roomy:PermitLimit", "50"), ("Policies:roomy:WindowSeconds", "3600"));
        var map = MapOf(Stored("lax", "roomy", signUp: signUp));
        var (host, _) = await StartHost(config, map);
        using var running = host;
        var client = host.GetTestClient();

        map.SubmissionOf("lax").Should().BeNull("a caller naming this tenant would not join it, so its policy is not theirs to pick");
        (await Many(3, () => Register(client, "lax"))).Should().Equal(Ok, Ok, Refused);
    }

    [Fact]
    public async Task The_default_bucket_refuses_with_the_status_header_and_body_the_registration_limit_always_sent()
    {
        var (host, _) = await StartHost(Config(("Registration:PermitLimit", "1")), MapOf(Stored("plain")));
        using var running = host;
        var client = host.GetTestClient();
        (await Register(client, "plain")).Should().Be(Ok);

        var request = new HttpRequestMessage(HttpMethod.Post, "/register");
        request.Headers.Add(IpHeader, SocketIp);
        request.Headers.Add("X-Tenant", "plain");
        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(Refused);
        response.Headers.GetValues("Retry-After").Should().Equal("3600");
        (await response.Content.ReadAsStringAsync()).Should().Be("Too many requests. Please try again later.");
    }

    [Fact]
    public async Task A_policy_counted_per_tenant_counts_every_address_together()
    {
        var config = Config(("Policies:cap:PermitLimit", "2"), ("Policies:cap:WindowSeconds", "3600"));
        var (host, _) = await StartHost(config, MapOf(Stored("shop", "cap", TenantSubmissionPartition.Tenant), Stored("other")));
        using var running = host;
        var client = host.GetTestClient();

        (await Register(client, "shop", ip: "203.0.113.41")).Should().Be(Ok);
        (await Register(client, "shop", ip: "203.0.113.42")).Should().Be(Ok);
        (await Register(client, "shop", ip: "203.0.113.43")).Should().Be(Refused);
        (await Register(client, "other", ip: "203.0.113.43")).Should().Be(Ok, "another tenant is not in that count");
    }

    [Theory]
    [InlineData("removed-limit", null)]
    [InlineData("by-user", "User")]
    [InlineData("by-key", "ApiKey")]
    public async Task A_policy_that_is_gone_or_cannot_count_a_sign_up_falls_back_to_the_default_and_warns_once(string named, string? partition)
    {
        var config = new List<(string, string)> { ("Registration:PermitLimit", "2") };
        if (partition is not null)
        {
            config.Add(($"Policies:{named}:PermitLimit", "50"));
            config.Add(($"Policies:{named}:Partition", partition));
        }

        var (host, logs) = await StartHost(Config(config.ToArray()), MapOf(Stored("stale", named)));
        using var running = host;
        var client = host.GetTestClient();

        (await Many(4, () => Register(client, "stale"))).Should().BeEquivalentTo(new[] { Ok, Ok, Refused, Refused }, o => o.WithStrictOrdering(), "the registration limit applies, and nothing answers 500");
        var warned = logs.Warnings.Where(w => w.Contains("submission rate limit")).ToList();
        warned.Should().HaveCount(1, "once per tenant and name, not once per request");
        warned[0].Should().Contain("stale").And.Contain(named);
    }

    [Fact]
    public async Task A_tenant_that_is_not_active_or_not_registered_has_no_policy()
    {
        var config = Config(("Registration:PermitLimit", "2"), ("Policies:roomy:PermitLimit", "50"));
        var map = MapOf(Stored("paused", "roomy", status: TenantStatus.Suspended));
        var (host, _) = await StartHost(config, map);
        using var running = host;
        var client = host.GetTestClient();

        map.SubmissionOf("paused").Should().BeNull();
        map.SubmissionOf("nobody").Should().BeNull();
        (await Many(3, () => Register(client, "paused", ip: "203.0.113.61"))).Should().Equal(Ok, Ok, Refused);
        (await Many(3, () => Register(client, "nobody", ip: "203.0.113.62"))).Should().Equal(Ok, Ok, Refused);
    }

    [Fact]
    public void A_tenant_that_names_no_limit_is_left_out_of_the_map_and_a_name_is_trimmed()
    {
        var map = MapOf(Stored("blank", "  "), Stored("none"), Stored("named", " roomy "));

        map.SubmissionOf("blank").Should().BeNull();
        map.SubmissionOf("none").Should().BeNull();
        map.SubmissionOf("named")!.RateLimit.Should().Be("roomy", "the name is trimmed the way a save trims it");
    }

    [Fact]
    public async Task The_verify_route_is_not_counted_here()
    {
        var config = Config(("Registration:PermitLimit", "1"), ("Policies:strict:PermitLimit", "1"));
        var (host, _) = await StartHost(config, MapOf(Stored("shop", "strict")));
        using var running = host;
        var client = host.GetTestClient();

        (await Many(4, () => Register(client, "shop", path: "/verify"))).Should().HaveCount(4).And.OnlyContain(c => c == Ok);
    }
}
