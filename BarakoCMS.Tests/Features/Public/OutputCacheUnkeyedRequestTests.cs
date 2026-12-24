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

/// <summary>Requests that cannot be keyed skip the output cache.</summary>
/// <remarks>
/// Each test holds one read while it writes its answer, then makes a different read, which runs on its
/// own. A repeat that asks Postgres again shows that the request really could not be keyed.
/// </remarks>
[Collection("Integration2")]
public class OutputCacheUnkeyedRequestTests(IntegrationTestFixture fixture)
{
    private const string Resolve = "/api/public/redirects/resolve?path=";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private static CancellationToken Ct => ShareLinkTestHost.Ct;

    private sealed record Host(WebApplicationFactory<Program> Factory, CapturingMartenLogger Logger, Gate Gate)
    {
        public IDocumentStore Store => Factory.Services.GetRequiredService<IDocumentStore>();
    }

    [Fact]
    public async Task Redirect_lookups_that_cannot_be_keyed_skip_the_output_cache()
    {
        var host = NewHost(responseCache: false);
        await using var factory = host.Factory;
        var tenant = await TenantAsync();
        await RedirectAsync(host, tenant, "/old-one", "/new-one");
        await RedirectAsync(host, tenant, "/old-two", "/new-two");
        using var client = In(host, tenant);

        await ReadTogetherAsync(
            host.Gate,
            (client, $"{Resolve}/old-one%1F", "/new-one"),
            (client, $"{Resolve}/old-two%1F", "/new-two"));

        await AssertNotKeptAsync(host, client, $"{Resolve}/old-two%1F", "/old-two");
    }

    [Fact]
    public async Task Redirect_lookups_from_two_tenants_that_cannot_be_keyed_skip_the_output_cache()
    {
        var host = NewHost(responseCache: false);
        await using var factory = host.Factory;
        var one = await TenantAsync();
        var two = await TenantAsync();
        await RedirectAsync(host, one, "/old", "/new-one");
        await RedirectAsync(host, two, "/old", "/new-two");
        using var first = In(host, one);
        using var second = In(host, two);

        await ReadTogetherAsync(
            host.Gate,
            (first, $"{Resolve}/old%1F", "/new-one"),
            (second, $"{Resolve}/old%1F", "/new-two"));

        await AssertNotKeptAsync(host, second, $"{Resolve}/old%1F", "/old");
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
    [InlineData("nothing", true)]
    [InlineData("path base", false)]
    [InlineData("path", false)]
    [InlineData("query value", false)]
    [InlineData("query key", false)]
    [InlineData("named query value", false)]
    [InlineData("header", false)]
    [InlineData("vary value", false)]
    public void A_request_stays_in_the_output_cache_only_when_it_can_be_keyed(string part, bool cached)
    {
        const string separator = "\u001f";
        var http = new DefaultHttpContext();
        var context = new OutputCacheContext { HttpContext = http, EnableOutputCaching = true };
        context.CacheVaryByRules.QueryKeys = part == "named query value" ? "path" : "*";
        context.CacheVaryByRules.HeaderNames = "X-Tenant";
        context.CacheVaryByRules.VaryByValues["tenant"] = part == "vary value" ? separator : "one";
        http.Request.PathBase = part == "path base" ? $"/{separator}" : "/base";
        http.Request.Path = part == "path" ? $"/{separator}" : "/read";
        http.Request.QueryString = new QueryString(part switch
        {
            "query value" => "?a=%1F",
            "query key" => "?%1F=1",
            "named query value" => "?path=%1E",
            _ => "?a=1",
        });
        http.Request.Headers["X-Tenant"] = part == "header" ? separator : "one";

        KeyableRequestPolicy.SkipIfUnkeyable(context);

        context.EnableOutputCaching.Should().Be(cached);
    }

    private static async Task ReadTogetherAsync(
        Gate gate,
        (HttpClient Client, string Url, string Answer) held,
        (HttpClient Client, string Url, string Answer) other)
    {
        var first = ReadAsync(held.Client, held.Url, hold: true);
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

    private static async Task<string> ReadAsync(HttpClient client, string url, bool hold = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (hold)
            request.Headers.Add(Gate.Header, "1");
        var response = await client.SendAsync(request, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private Host NewHost(bool responseCache)
    {
        var logger = new CapturingMartenLogger(keepRaw: false);
        var gate = new Gate();
        var settings = new Dictionary<string, string?>
        {
            ["Delivery:ResponseCache:Enabled"] = responseCache ? "true" : "false",
        };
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
