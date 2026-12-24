using System.Net;
using barakoCMS.Infrastructure.Caching;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Site;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Public;

/// <summary>When the output cache does not let one request use what another one made.</summary>
/// <remarks>
/// Some tests hold one read while it writes its answer and then make a second one. Where the two have
/// no key, a repeat that asks Postgres again shows that the request really could not be keyed.
/// </remarks>
[Collection("Integration1")]
public class OutputCacheSharingTests(IntegrationTestFixture fixture)
{
    private const string Resolve = "/api/public/redirects/resolve?path=";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private static CancellationToken Ct => ShareLinkTestHost.Ct;

    private sealed record Host(WebApplicationFactory<Program> Factory, CapturingMartenLogger Logger, Gate Gate)
    {
        public IDocumentStore Store => Factory.Services.GetRequiredService<IDocumentStore>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redirect_lookups_that_cannot_be_keyed_skip_the_output_cache(bool secondSite)
    {
        var host = NewHost(responseCache: false);
        await using var factory = host.Factory;
        var site = await TenantAsync();
        var other = secondSite ? await TenantAsync() : site;
        var from = secondSite ? "/old" : "/old-two";
        await RedirectAsync(host, site, "/old", "/new-one");
        await RedirectAsync(host, other, from, "/new-two");
        using var first = In(host, site);
        using var second = In(host, other);
        var url = $"{Resolve}{from}%1F";

        await ReadTogetherAsync(host.Gate, (first, $"{Resolve}/old%1F", "/new-one"), (second, url, "/new-two"));

        await AssertNotKeptAsync(host, second, url, from);
    }

    [Theory]
    [InlineData("query value")]
    [InlineData("query key")]
    [InlineData("header")]
    public async Task Entry_reads_that_cannot_be_keyed_skip_the_output_cache(string part)
    {
        var host = NewHost(responseCache: true);
        await using var factory = host.Factory;
        var tenant = await TenantAsync();
        var type = $"unk{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "first", "first-title");
        await EntryAsync(host, tenant, type, "second", "second-title");
        using var client = In(host, tenant);
        var query = part switch { "query value" => "?note=%1F", "query key" => "?%1F=1", _ => "" };
        if (part == "header")
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://site\u001f.example");

        await ReadTogetherAsync(
            host.Gate,
            (client, $"/api/public/{type}/first{query}", "first-title"),
            (client, $"/api/public/{type}/second{query}", "second-title"));

        await AssertNotKeptAsync(host, client, $"/api/public/{type}/second{query}", type);
    }

    [Theory]
    [InlineData("?%C5%BFort=title", "?sort=title")]
    [InlineData("?sort=title&sort=-title", "?sort=-title&sort=title")]
    public async Task Entry_lists_with_different_query_strings_are_kept_apart(string stored, string asked)
    {
        var host = NewHost(responseCache: true);
        await using var factory = host.Factory;
        var tenant = await TenantAsync();
        var type = $"unk{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "first", "alpha-title");
        await EntryAsync(host, tenant, type, "second", "beta-title");
        using var client = In(host, tenant);

        var before = await ReadAsync(client, $"/api/public/{type}{stored}");
        var answer = await ReadAsync(client, $"/api/public/{type}{asked}");

        before.Should().MatchRegex("beta-title.*alpha-title", "the first read is answered as it was sent");
        answer.Should().MatchRegex("alpha-title.*beta-title");
    }

    [Theory]
    [InlineData("nothing", true)]
    [InlineData("repeated query values in order", true)]
    [InlineData("cache key prefix", false)]
    [InlineData("path base", false)]
    [InlineData("path", false)]
    [InlineData("query value", false)]
    [InlineData("query name", false)]
    [InlineData("equals in a query name", false)]
    [InlineData("query name that upper casing changes", false)]
    [InlineData("query values out of order", false)]
    [InlineData("named query value", false)]
    [InlineData("named query values out of order", false)]
    [InlineData("header", false)]
    [InlineData("header values out of order", false)]
    [InlineData("route value", false)]
    [InlineData("vary value", false)]
    [InlineData("vary value name", false)]
    public void A_request_stays_in_the_output_cache_only_when_it_has_a_key_of_its_own(string part, bool cached)
    {
        var context = new OutputCacheContext { HttpContext = new DefaultHttpContext(), EnableOutputCaching = true };
        context.HttpContext.Request.PathBase = "/base";
        context.HttpContext.Request.Path = "/read";
        context.HttpContext.Request.QueryString = new QueryString("?a=1");
        context.HttpContext.Request.Headers["X-Tenant"] = "one";
        context.CacheVaryByRules.QueryKeys = "*";
        context.CacheVaryByRules.HeaderNames = "X-Tenant";
        context.CacheVaryByRules.VaryByValues["tenant"] = "one";
        Change(context, part);

        KeyableRequestPolicy.SkipIfUnkeyable(context);

        context.EnableOutputCaching.Should().Be(cached);
    }

    private static void Change(OutputCacheContext context, string part)
    {
        const string separator = "\u001f";
        var request = context.HttpContext.Request;
        var rules = context.CacheVaryByRules;
        if (part.StartsWith("named ", StringComparison.Ordinal))
            rules.QueryKeys = "path";

        switch (part)
        {
            case "nothing": break;
            case "repeated query values in order": request.QueryString = new("?a=1&a=2"); break;
            case "cache key prefix": rules.CacheKeyPrefix = separator; break;
            case "path base": request.PathBase = $"/{separator}"; break;
            case "path": request.Path = $"/{separator}"; break;
            case "query value": request.QueryString = new("?a=%1F"); break;
            case "query name": request.QueryString = new("?%1F=1"); break;
            case "equals in a query name": request.QueryString = new("?q%3D1=1"); break;
            case "query name that upper casing changes": request.QueryString = new("?%C5%BFort=title"); break;
            case "query values out of order": request.QueryString = new("?a=2&a=1"); break;
            case "named query value": request.QueryString = new("?path=%1E"); break;
            case "named query values out of order": request.QueryString = new("?path=b&path=a"); break;
            case "header": request.Headers["X-Tenant"] = separator; break;
            case "header values out of order": request.Headers["X-Tenant"] = new[] { "two", "one" }; break;
            case "route value":
                rules.RouteValueNames = "id";
                request.RouteValues["id"] = separator;
                break;
            case "vary value": rules.VaryByValues["tenant"] = separator; break;
            case "vary value name": rules.VaryByValues[separator] = "one"; break;
            default: throw new ArgumentOutOfRangeException(nameof(part), part, "Unknown case.");
        }
    }

    [Theory]
    [InlineData("entry list")]
    [InlineData("redirect")]
    public async Task A_read_waiting_on_an_answer_over_the_size_limit_gets_the_whole_answer(string route)
    {
        var host = NewHost(
            responseCache: true,
            ("Delivery:ResponseCache:MaxBodyKilobytes", "1"),
            // The private site answer is kept, so the second read reaches the output cache without waiting.
            ("Delivery:PrivateSite:CacheSeconds", "3600"));
        await using var factory = host.Factory;
        var arrival = new Arrival();
        host = host with
        {
            Factory = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(arrival);
                services.AddSingleton<IOutputCacheStore>(arrival);
            })),
        };
        var tenant = await TenantAsync();
        var url = await LargeAnswerAsync(host, tenant, route);
        using var client = In(host, tenant);
        var whole = await ReadAsync(client, url);
        whole.Length.Should().BeGreaterThan(1024, "the control: the answer is over the limit");

        var first = ReadAsync(client, url, Gate.Header);
        await host.Gate.Held.WaitAsync(Bound, Ct);
        var second = ReadAsync(client, url, Arrival.Header);
        var waiting = await arrival.Arrived.WaitAsync(Bound, Ct);
        waiting.Should().BeTrue("the second read has looked the answer up and is waiting for the first");
        host.Gate.Release();

        (await second).Should().Be(whole);
        (await first).Should().Be(whole);
    }

    private static async Task<string> LargeAnswerAsync(Host host, string tenant, string route)
    {
        if (route == "redirect")
        {
            await RedirectAsync(host, tenant, "/long", $"/{new string('a', 1500)}");
            return $"{Resolve}/long";
        }

        var type = $"big{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "first", new string('a', 900));
        await EntryAsync(host, tenant, type, "second", new string('b', 900));
        return $"/api/public/{type}";
    }

    private static async Task ReadTogetherAsync(
        Gate gate,
        (HttpClient Client, string Url, string Answer) held,
        (HttpClient Client, string Url, string Answer) other)
    {
        var first = ReadAsync(held.Client, held.Url, Gate.Header);
        await gate.Held.WaitAsync(Bound, Ct);
        var second = ReadAsync(other.Client, other.Url);
        var finishedWhileHeld = await Task.WhenAny(second, Task.Delay(Bound, Ct)) == second;
        gate.Release();

        (await second).Should().Contain(other.Answer);
        finishedWhileHeld.Should().BeTrue("it does not wait for the read that is held");
        (await first).Should().Contain(held.Answer);
    }

    private static async Task AssertNotKeptAsync(Host host, HttpClient client, string url, string parameter)
    {
        host.Logger.Commands.Clear();
        await ReadAsync(client, url);
        host.Logger.Commands.Should().Contain(c => c.Parameters.Contains(parameter), "a repeat asks Postgres again");
    }

    private static async Task<string> ReadAsync(HttpClient client, string url, string? mark = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (mark is not null)
            request.Headers.Add(mark, "1");
        var response = await client.SendAsync(request, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private Host NewHost(bool responseCache, params (string Key, string Value)[] more)
    {
        var logger = new CapturingMartenLogger(keepRaw: false);
        var gate = new Gate();
        var settings = new Dictionary<string, string?>
        {
            ["Delivery:ResponseCache:Enabled"] = responseCache ? "true" : "false",
        };
        foreach (var (key, value) in more)
            settings[key] = value;
        var factory = fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            builder.ConfigureServices(services =>
            {
                services.ConfigureMarten(options => options.Logger(logger));
                services.AddSingleton<IStartupFilter>(gate);
            });
        });
        return new Host(factory, logger, gate);
    }

    private static HttpClient In(Host host, string tenant)
    {
        var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, ShareLinkTestHost.NextIp());
        return client;
    }

    private async Task<string> TenantAsync()
    {
        var slug = $"unk-{Guid.NewGuid():N}"[..14].ToLowerInvariant();
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = $"0 {slug}" });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    private static async Task RedirectAsync(Host host, string tenant, string from, string to)
    {
        await using var session = host.Store.LightweightSession(tenant);
        session.Store(new UrlRedirect { Id = Guid.NewGuid(), FromPath = from, ToPath = to });
        await session.SaveChangesAsync(Ct);
    }

    private static async Task DefineAsync(Host host, string tenant, string type)
    {
        await using var session = host.Store.LightweightSession(tenant);
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            IsPubliclyDeliverable = true,
            Fields =
            [
                new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" },
                new FieldDefinition { Name = "Slug", DisplayName = "Slug", Type = "slug" },
            ],
        });
        await session.SaveChangesAsync(Ct);
    }

    private static async Task EntryAsync(Host host, string tenant, string type, string slug, string title)
    {
        await using var session = host.Store.LightweightSession(tenant);
        session.Store(new Content
        {
            Id = Guid.NewGuid(),
            ContentType = type,
            Status = ContentStatus.Published,
            Sensitivity = SensitivityLevel.Public,
            Data = new Dictionary<string, object> { ["Title"] = title, ["Slug"] = slug },
            SearchText = title,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>A cache store that keeps nothing and tells when the marked request is waiting.</summary>
    /// <remarks>
    /// The request is waiting when it has looked its answer up and then stopped without finishing, all in
    /// the one call that started it. A request that stops earlier reports false.
    /// </remarks>
    private sealed class Arrival : IStartupFilter, IOutputCacheStore
    {
        public const string Header = "X-Test-Arrive";
        private readonly TaskCompletionSource<bool> _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _lookups;

        public Task<bool> Arrived => _arrived.Task;

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lookups);
            return ValueTask.FromResult<byte[]?>(null);
        }

        public ValueTask SetAsync(
            string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, pipeline) =>
            {
                var before = Volatile.Read(ref _lookups);
                var running = pipeline();
                if (context.Request.Headers.ContainsKey(Header))
                    _arrived.TrySetResult(Volatile.Read(ref _lookups) > before && !running.IsCompleted);
                await running;
            });
            next(app);
        };
    }

    /// <summary>Holds the request that asks for it at its first write, until it is released.</summary>
    private sealed class Gate : IStartupFilter
    {
        public const string Header = "X-Test-Hold";
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Held => _held.Task;

        public void Release() => _released.TrySetResult();

        public async Task HoldAsync()
        {
            _held.TrySetResult();
            await _released.Task;
        }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, pipeline) =>
            {
                if (context.Request.Headers.ContainsKey(Header))
                    context.Response.Body = new HeldStream(context.Response.Body, this);
                await pipeline();
            });
            next(app);
        };
    }

    private sealed class HeldStream(Stream inner, Gate gate) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await gate.HoldAsync();
            await inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
