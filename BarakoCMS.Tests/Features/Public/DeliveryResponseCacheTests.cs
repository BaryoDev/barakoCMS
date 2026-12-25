using System.Net;
using barakoCMS.Infrastructure.Caching;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Infrastructure.Viewers;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Site;
using FluentAssertions;
using Marten;
using Marten.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BarakoCMS.Tests.Features.Public;

/// <summary>
/// The delivery response cache (#562): a second identical read does not reach Postgres, no entry
/// crosses a tenant or an audience, a publish and an unpublish show on the next read, and the cache
/// is off and bounded unless it is told otherwise.
/// </summary>
/// <remarks>
/// Each host keeps its own cache, so every write goes through the host that is read from. The count
/// is Marten's own statements, not a stopwatch.
/// </remarks>
[Collection("Integration2")]
public class DeliveryResponseCacheTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => ShareLinkTestHost.Ct;

    private sealed record Host(WebApplicationFactory<Program> Factory, CapturingMartenLogger Logger)
    {
        public IDocumentStore Store => Factory.Services.GetRequiredService<IDocumentStore>();

        public IConfiguration Config => Factory.Services.GetRequiredService<IConfiguration>();
    }

    /// <summary>
    /// One host per distinct set of settings, kept for the run. Every test reads and writes its own
    /// tenant and content type, so a cached response, a tag or a logged statement from one test is
    /// never one another test looks at. A test whose settings differ asks for its own host.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Host>> Shared = new();

    private Host HostWith(params (string Key, string Value)[] settings)
    {
        var all = settings.ToDictionary(s => s.Key, s => (string?)s.Value);
        var key = string.Join('|', all.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        return Shared.GetOrAdd(key, _ => new Lazy<Host>(() => Build(all))).Value;
    }

    private Host Build(Dictionary<string, string?> settings)
    {
        var logger = new CapturingMartenLogger(keepRaw: false);
        var derived = fixture.WithRunScopedHost(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            builder.ConfigureServices(services => services.ConfigureMarten(options => options.Logger(logger)));
        });
        return new Host(derived, logger);
    }

    private Host Cached(params (string Key, string Value)[] more) =>
        HostWith([("Delivery:ResponseCache:Enabled", "true"), .. more]);

    private static HttpClient In(Host host, string? tenant)
    {
        var client = host.Factory.CreateClient();
        if (tenant is not null)
            client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, ShareLinkTestHost.NextIp());
        return client;
    }

    private static HttpClient ByHost(Host host, string tenant)
    {
        var client = host.Factory.CreateClient();
        client.BaseAddress = new Uri($"http://{tenant}.example.com");
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, ShareLinkTestHost.NextIp());
        return client;
    }

    private async Task<string> TenantAsync()
    {
        var slug = $"rsp-{Guid.NewGuid():N}"[..14].ToLowerInvariant();
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = $"0 {slug}" });
        await session.SaveChangesAsync(Ct);
        return slug;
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
                new FieldDefinition { Name = "Body", DisplayName = "Body", Type = "markdown" },
                new FieldDefinition { Name = "Perk", DisplayName = "Perk", Type = "string", Sensitivity = SensitivityLevel.Members },
            ],
        });
        await session.SaveChangesAsync(Ct);
    }

    private static async Task<Guid> EntryAsync(
        Host host, string tenant, string type, string slug, string marker,
        ContentStatus status = ContentStatus.Published,
        SensitivityLevel sensitivity = SensitivityLevel.Public,
        Guid? id = null)
    {
        var entry = id ?? Guid.NewGuid();
        await using var session = host.Store.LightweightSession(tenant);
        var content = await session.LoadAsync<Content>(entry, Ct) ?? new Content { Id = entry, CreatedAt = DateTime.UtcNow };
        content.ContentType = type;
        content.Status = status;
        content.Sensitivity = sensitivity;
        content.Data = new Dictionary<string, object> { ["Title"] = marker, ["Slug"] = slug, ["Body"] = marker };
        content.SearchText = marker;
        content.UpdatedAt = DateTime.UtcNow;
        session.Store(content);
        await session.SaveChangesAsync(Ct);
        return entry;
    }

    private static async Task<string> BodyAsync(HttpClient client, string url, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await client.GetAsync(url, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(expected, body);
        return body;
    }

    private static int Reads(Host host, string type) =>
        host.Logger.Commands.Count(c => c.Parameters.Contains(type));

    [Fact]
    public async Task A_second_identical_read_does_not_reach_the_database()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        var marker = $"MARK{Guid.NewGuid():N}";
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "the-entry", marker);
        using var client = In(host, tenant);

        var first = await BodyAsync(client, $"/api/public/{type}/the-entry");
        first.Should().Contain(marker);
        Reads(host, type).Should().BePositive("the first read has to ask Postgres, or the check below proves nothing");

        host.Logger.Commands.Clear();
        var second = await BodyAsync(client, $"/api/public/{type}/the-entry");

        second.Should().Be(first);
        Reads(host, type).Should().Be(0, "a repeat is answered from the cache, not from Postgres");

        var list = await BodyAsync(client, $"/api/public/{type}");
        host.Logger.Commands.Clear();
        (await BodyAsync(client, $"/api/public/{type}")).Should().Be(list);
        Reads(host, type).Should().Be(0);
    }

    [Fact]
    public async Task A_read_is_not_cached_unless_the_cache_is_turned_on()
    {
        var host = HostWith();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "the-entry", "plain");
        using var client = In(host, tenant);

        await BodyAsync(client, $"/api/public/{type}/the-entry");
        host.Logger.Commands.Clear();
        await BodyAsync(client, $"/api/public/{type}/the-entry");

        Reads(host, type).Should().BePositive("with the cache off every read asks Postgres, as before");
    }

    [Fact]
    public async Task A_tenant_never_gets_another_tenants_bytes_for_the_same_path()
    {
        var host = Cached();
        var a = await TenantAsync();
        var b = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        var markerA = $"AAAA{Guid.NewGuid():N}";
        var markerB = $"BBBB{Guid.NewGuid():N}";
        await DefineAsync(host, a, type);
        await DefineAsync(host, b, type);
        await EntryAsync(host, a, type, "same-slug", markerA);
        await EntryAsync(host, b, type, "same-slug", markerB);
        using var clientA = ByHost(host, a);
        using var clientB = ByHost(host, b);

        var url = $"/api/public/{type}/same-slug";
        (await BodyAsync(clientA, url)).Should().Contain(markerA);
        (await BodyAsync(clientA, url)).Should().Contain(markerA);

        var forB = await BodyAsync(clientB, url);
        forB.Should().Contain(markerB);
        forB.Should().NotContain(markerA);

        var list = await BodyAsync(clientB, $"/api/public/{type}");
        list.Should().Contain(markerB);
        list.Should().NotContain(markerA);
    }

    private sealed class SetsCookieWhenAsked : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, pipeline) =>
            {
                if (context.Request.Query.ContainsKey("withcookie"))
                    context.Response.Headers.SetCookie = "probe=1; path=/";
                await pipeline();
            });
            next(app);
        };
    }

    private async Task<(Host Host, string Tenant, string Type)> SeededAsync(params (string Key, string Value)[] more)
    {
        var host = Cached(more);
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        return (host, tenant, type);
    }

    [Fact]
    public async Task Page_one_and_page_two_of_a_list_do_not_share_an_entry()
    {
        var (host, tenant, type) = await SeededAsync();
        var first = $"FIRST{Guid.NewGuid():N}";
        var second = $"SECOND{Guid.NewGuid():N}";
        await EntryAsync(host, tenant, type, "one", first);
        await EntryAsync(host, tenant, type, "two", second);
        using var client = In(host, tenant);
        var pageOne = $"/api/public/{type}?pageSize=1&page=1";
        var pageTwo = $"/api/public/{type}?pageSize=1&page=2";

        var one = await BodyAsync(client, pageOne);
        (await BodyAsync(client, pageOne)).Should().Be(one);
        var two = await BodyAsync(client, pageTwo);

        two.Should().NotBe(one, "the query string is part of the key");
        var both = one + two;
        both.Should().Contain(first);
        both.Should().Contain(second);
    }

    [Fact]
    public async Task Two_paths_differing_only_in_case_do_not_share_an_entry()
    {
        var (host, tenant, type) = await SeededAsync();
        await EntryAsync(host, tenant, type, "the-entry", "marker");
        using var client = In(host, tenant);

        await BodyAsync(client, $"/api/public/{type}/the-entry");
        host.Logger.Commands.Clear();
        await BodyAsync(client, $"/api/public/{type}/the-entry");
        Reads(host, type).Should().Be(0, "the control: the same path again is cached");

        host.Logger.Commands.Clear();
        await BodyAsync(client, $"/api/public/{type}/THE-ENTRY");

        Reads(host, type).Should().BePositive("a path in another case is its own entry");
    }

    [Fact]
    public async Task A_response_that_sets_a_cookie_is_not_cached()
    {
        var cached = Cached();
        await using var factory = cached.Factory.WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddTransient<IStartupFilter, SetsCookieWhenAsked>()));
        var shaped = cached with { Factory = factory };
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(shaped, tenant, type);
        await EntryAsync(shaped, tenant, type, "the-entry", "marker");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, ShareLinkTestHost.NextIp());
        var plain = $"/api/public/{type}/the-entry";
        var cookie = plain + "?withcookie=1";

        var response = await client.GetAsync(cookie, Ct);
        response.Headers.TryGetValues("Set-Cookie", out var cookies).Should().BeTrue("the probe has to set the cookie");
        cookies.Should().NotBeEmpty();
        shaped.Logger.Commands.Clear();
        await client.GetAsync(cookie, Ct);
        Reads(shaped, type).Should().BePositive("a response with Set-Cookie is never stored");

        await BodyAsync(client, plain);
        shaped.Logger.Commands.Clear();
        await BodyAsync(client, plain);
        Reads(shaped, type).Should().Be(0, "the control: the same read without the cookie is cached");
    }

    [Theory]
    [InlineData("feed")]
    [InlineData("sitemap")]
    [InlineData("description")]
    public async Task The_feed_the_sitemap_and_the_type_description_are_served_from_the_cache(string route)
    {
        // The private-site gate reads Postgres before the cache and remembers the answer for 5 seconds.
        // The feed and sitemap counter takes every command in this tenant, so a slow first read would
        // let that expire. Other tenants are left out: the host's background work runs beside the test.
        var (host, tenant, type) = await SeededAsync(("Feeds:SiteUrl", "https://example.com"), ("Delivery:PrivateSite:CacheSeconds", "3600"));
        await EntryAsync(host, tenant, type, "the-entry", "marker");
        using var client = In(host, tenant);
        var url = route switch
        {
            "feed" => $"/api/public/{type}/feed.xml",
            "sitemap" => "/api/public/sitemap.xml",
            _ => $"/api/public/types/{type}/description",
        };

        var first = await BodyAsync(client, url);
        first.Should().NotBeEmpty();
        string[] Asked() => host.Logger.Commands
            .Where(c => c.Parameters.Contains(route == "description" ? type : tenant))
            .Select(c => c.Sql)
            .ToArray();
        Asked().Should().NotBeEmpty("the first read has to ask Postgres, or the check below proves nothing");
        host.Logger.Commands.Clear();
        var second = await BodyAsync(client, url);

        second.Should().Be(first);
        Asked().Should().BeEmpty($"a repeat of the {route} route is answered from the cache");
    }

    [Fact]
    public async Task A_viewer_and_an_anonymous_caller_never_share_an_entry()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        var open = $"OPEN{Guid.NewGuid():N}";
        var members = $"MEMB{Guid.NewGuid():N}";
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "open-entry", open);
        await EntryAsync(host, tenant, type, "members-entry", members, sensitivity: SensitivityLevel.Members);
        var viewer = ViewerToken.Create(host.Factory.Services.GetRequiredService<barakoCMS.Infrastructure.Auth.IJwtMinter>(), host.Config, tenant, "member-1").Token;
        var url = $"/api/public/{type}";

        using var anonymous = In(host, tenant);
        using var member = In(host, tenant);
        member.DefaultRequestHeaders.Add(ViewerToken.Header, viewer);

        var anonymousFirst = await BodyAsync(anonymous, url);
        anonymousFirst.Should().Contain(open);
        anonymousFirst.Should().NotContain(members);
        await BodyAsync(anonymous, url);

        var forViewer = await BodyAsync(member, url);
        forViewer.Should().Contain(members, "a cached anonymous list must not stand in for the viewer's");

        var anonymousAgain = await BodyAsync(anonymous, url);
        anonymousAgain.Should().NotContain(members, "what a viewer was shown must not be stored for anonymous callers");
    }

    [Fact]
    public async Task A_publish_shows_on_the_next_read_and_an_unpublish_takes_the_entry_away()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        var existing = $"OLD{Guid.NewGuid():N}";
        var fresh = $"NEW{Guid.NewGuid():N}";
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "existing", existing);
        var id = await EntryAsync(host, tenant, type, "fresh", fresh, ContentStatus.Draft);
        using var client = In(host, tenant);
        var list = $"/api/public/{type}";

        var before = await BodyAsync(client, list);
        before.Should().Contain(existing);
        before.Should().NotContain(fresh);
        await BodyAsync(client, list);
        await BodyAsync(client, $"/api/public/{type}/fresh", HttpStatusCode.NotFound);

        await EntryAsync(host, tenant, type, "fresh", fresh, ContentStatus.Published, id: id);

        (await BodyAsync(client, list)).Should().Contain(fresh, "the publish evicts the cached list within the same request cycle");
        (await BodyAsync(client, $"/api/public/{type}/fresh")).Should().Contain(fresh);
        (await BodyAsync(client, $"/api/public/{type}/fresh")).Should().Contain(fresh);

        await EntryAsync(host, tenant, type, "fresh", fresh, ContentStatus.Draft, id: id);

        (await BodyAsync(client, list)).Should().NotContain(fresh);
        await BodyAsync(client, $"/api/public/{type}/fresh", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_publish_clears_the_cached_response_within_one_second()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        var old = $"OLD{Guid.NewGuid():N}";
        var fresh = $"NEW{Guid.NewGuid():N}";
        await DefineAsync(host, tenant, type);
        var id = await EntryAsync(host, tenant, type, "timed", old);
        using var client = In(host, tenant);
        var single = $"/api/public/{type}/timed";
        var list = $"/api/public/{type}";

        foreach (var url in new[] { single, list })
        {
            (await BodyAsync(client, url)).Should().Contain(old);
            host.Logger.Commands.Clear();
            await BodyAsync(client, url);
            Reads(host, type).Should().Be(0, $"the control: the repeat of {url} is a cache hit");
        }

        await EntryAsync(host, tenant, type, "timed", fresh, ContentStatus.Published, id: id);
        var published = System.Diagnostics.Stopwatch.StartNew();

        foreach (var url in new[] { single, list })
        {
            var stale = true;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (stale && DateTime.UtcNow < deadline)
            {
                stale = !(await BodyAsync(client, url)).Contains(fresh);
                if (stale)
                    await Task.Delay(50, Ct);
            }

            stale.Should().BeFalse($"{url} must show the new value, and the poll stops at 5 seconds");
            published.Elapsed.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(1),
                $"a publish clears the cached {url} within one second");
        }
    }

    [Fact]
    public async Task A_publish_in_one_tenant_leaves_another_tenants_cache_alone()
    {
        var host = Cached();
        var a = await TenantAsync();
        var b = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        var marker = $"KEEP{Guid.NewGuid():N}";
        await DefineAsync(host, a, type);
        await DefineAsync(host, b, type);
        await EntryAsync(host, b, type, "kept", marker);
        using var clientB = In(host, b);

        await BodyAsync(clientB, $"/api/public/{type}/kept");
        await EntryAsync(host, a, type, "other", "elsewhere");
        host.Logger.Commands.Clear();
        await BodyAsync(clientB, $"/api/public/{type}/kept");

        Reads(host, type).Should().Be(0, "a write in tenant A evicts only tenant A's tags");
    }

    [Fact]
    public async Task A_request_carrying_credentials_is_neither_served_from_nor_stored_in_the_cache()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "the-entry", "marker");
        var viewer = ViewerToken.Create(host.Factory.Services.GetRequiredService<barakoCMS.Infrastructure.Auth.IJwtMinter>(), host.Config, tenant, "member-1").Token;
        using var member = In(host, tenant);
        member.DefaultRequestHeaders.Add(ViewerToken.Header, viewer);

        await BodyAsync(member, $"/api/public/{type}/the-entry");
        host.Logger.Commands.Clear();
        await BodyAsync(member, $"/api/public/{type}/the-entry");

        Reads(host, type).Should().BePositive("a viewer's read is built for the viewer every time");
    }

    [Fact]
    public async Task A_body_over_the_size_bound_is_served_but_not_kept()
    {
        var host = Cached(("Delivery:ResponseCache:MaxBodyKilobytes", "1"));
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        var big = new string('x', 8 * 1024);
        await EntryAsync(host, tenant, type, "big-entry", big);
        using var client = In(host, tenant);

        var first = await BodyAsync(client, $"/api/public/{type}/big-entry");
        first.Length.Should().BeGreaterThan(1024);
        host.Logger.Commands.Clear();
        await BodyAsync(client, $"/api/public/{type}/big-entry");

        Reads(host, type).Should().BePositive("a response past MaxBodyKilobytes is never stored");
    }

    [Fact]
    public async Task A_commit_evicts_the_entry_by_the_tags_the_read_sent()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        var id = await EntryAsync(host, tenant, type, "tagged", "tag-marker");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}/tagged";

        var response = await client.GetAsync(url, Ct);
        var tags = response.Headers.GetValues("Surrogate-Key").SelectMany(v => v.Split(' ')).ToList();
        tags.Should().NotBeEmpty();
        tags.Should().Contain(barakoCMS.Infrastructure.Caching.DeliveryCache.Tag(tenant, barakoCMS.Infrastructure.Caching.CacheScope.Entry(id)));
        tags.Should().Contain(barakoCMS.Infrastructure.Caching.DeliveryCache.Tag(tenant, barakoCMS.Infrastructure.Caching.CacheScope.Type(type)));

        host.Logger.Commands.Clear();
        await BodyAsync(client, url);
        Reads(host, type).Should().Be(0, "the control: without a commit the repeat is cached");

        await EntryAsync(host, tenant, type, "tagged", "tag-marker", id: id);
        host.Logger.Commands.Clear();
        await BodyAsync(client, url);

        Reads(host, type).Should().BePositive("a commit on the entry evicts what was cached under its tags");
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("Cookie")]
    [InlineData("X-Share-Key")]
    [InlineData("?preview")]
    public async Task A_request_with_this_credential_is_never_cached(string credential)
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "the-entry", "marker");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}";
        if (credential == "?preview")
            url += "?preview=not-a-real-token";
        else if (credential == "Authorization")
            client.DefaultRequestHeaders.Add(credential, "Bearer not-a-real-token");
        else
            client.DefaultRequestHeaders.Add(credential, "a=b");

        await client.GetAsync(url, Ct);
        host.Logger.Commands.Clear();
        await client.GetAsync(url, Ct);

        Reads(host, type).Should().BePositive($"a request with {credential} is answered by the endpoint, not the cache");
    }

    [Fact]
    public async Task A_status_change_event_evicts_the_cached_read()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        var id = await EntryAsync(host, tenant, type, "evented", "marker");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}/evented";
        await BodyAsync(client, url);
        host.Logger.Commands.Clear();
        await BodyAsync(client, url);
        Reads(host, type).Should().Be(0, "the control: the repeat is cached");

        await using (var session = host.Store.LightweightSession(tenant))
        {
            session.Events.Append(id, new barakoCMS.Events.ContentStatusChanged(id, ContentStatus.Draft, Guid.NewGuid(), DateTime.UtcNow));
            await session.SaveChangesAsync(Ct);
        }
        host.Logger.Commands.Clear();
        await BodyAsync(client, url);

        Reads(host, type).Should().BePositive("an event on the stream, with no document in the commit, still evicts");
    }

    [Fact]
    public async Task A_scheduled_change_evicts_the_cached_list()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        var marker = $"SCHED{Guid.NewGuid():N}";
        await DefineAsync(host, tenant, type);
        var id = Guid.NewGuid();
        await using (var session = host.Store.LightweightSession(tenant))
        {
            session.Store(new Content
            {
                Id = id,
                ContentType = type,
                Status = ContentStatus.Published,
                Sensitivity = SensitivityLevel.Public,
                ScheduledSensitivity = SensitivityLevel.Hidden,
                ScheduledSensitivityAt = DateTime.UtcNow.AddMinutes(-2),
                Data = new Dictionary<string, object> { ["Title"] = marker, ["Slug"] = "sched", ["Body"] = marker },
                SearchText = marker,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await session.SaveChangesAsync(Ct);
        }
        using var client = In(host, tenant);
        (await BodyAsync(client, $"/api/public/{type}")).Should().Contain(marker);
        await BodyAsync(client, $"/api/public/{type}");

        await using (var session = host.Store.LightweightSession(tenant))
        {
            (await barakoCMS.Infrastructure.Services.ScheduledContentService.SweepTenantAsync(session, DateTime.UtcNow, Ct))
                .Should().Be(1);
        }

        (await BodyAsync(client, $"/api/public/{type}")).Should().NotContain(marker);
    }

    [Fact]
    public async Task A_deleted_entry_is_gone_from_the_next_read()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        var id = await EntryAsync(host, tenant, type, "doomed", "marker");
        using var client = In(host, tenant);
        await BodyAsync(client, $"/api/public/{type}/doomed");
        await BodyAsync(client, $"/api/public/{type}/doomed");

        await using (var session = host.Store.LightweightSession(tenant))
        {
            session.Delete<Content>(id);
            await session.SaveChangesAsync(Ct);
        }

        await BodyAsync(client, $"/api/public/{type}/doomed", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_type_definition_change_is_seen_on_the_next_read()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "typed", "marker");
        using var client = In(host, tenant);
        await BodyAsync(client, $"/api/public/{type}/typed");
        await BodyAsync(client, $"/api/public/{type}/typed");

        await using (var session = host.Store.LightweightSession(tenant))
        {
            var def = await session.Query<ContentTypeDefinition>().FirstAsync(d => d.Name == type, Ct);
            def.IsPubliclyDeliverable = false;
            session.Store(def);
            await session.SaveChangesAsync(Ct);
        }

        await BodyAsync(client, $"/api/public/{type}/typed", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Unpublishing_a_target_of_an_untyped_reference_drops_it_from_a_cached_list()
    {
        var host = Cached();
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        var other = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, other);
        await using (var session = host.Store.LightweightSession(tenant))
        {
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
                    new FieldDefinition { Name = "Related", DisplayName = "Related", Type = "reference" },
                ],
            });
            await session.SaveChangesAsync(Ct);
        }

        var target = await EntryAsync(host, tenant, other, "target", "target-marker");
        await using (var session = host.Store.LightweightSession(tenant))
        {
            session.Store(new Content
            {
                Id = Guid.NewGuid(),
                ContentType = type,
                Status = ContentStatus.Published,
                Sensitivity = SensitivityLevel.Public,
                Data = new Dictionary<string, object> { ["Title"] = "holder", ["Slug"] = "holder", ["Related"] = target.ToString() },
                SearchText = "holder",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await session.SaveChangesAsync(Ct);
        }

        using var client = In(host, tenant);
        var url = $"/api/public/{type}";
        (await BodyAsync(client, url)).Should().Contain(target.ToString());
        await BodyAsync(client, url);

        await EntryAsync(host, tenant, other, "target", "target-marker", ContentStatus.Draft, id: target);

        (await BodyAsync(client, url)).Should().NotContain(target.ToString());
    }

    [Fact]
    public async Task A_failure_working_out_the_tags_evicts_the_whole_tenant()
    {
        var store = Substitute.For<IOutputCacheStore>();
        var session = Substitute.For<IDocumentSession>();
        session.TenantId.Returns("acme");
        var commit = Substitute.For<IChangeSet>();
        commit.Inserted.Returns(_ => throw new InvalidOperationException("tags broke"));
        var listener = new DeliveryResponseCacheListener(store, NullLogger<DeliveryResponseCacheListener>.Instance);

        await listener.AfterCommitAsync(session, commit, CancellationToken.None);

        await store.Received(1).EvictByTagAsync(
            DeliveryCache.TenantTag(TenantScopes.SlugFor("acme")), Arg.Any<CancellationToken>());
        await store.Received(1).EvictByTagAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // Only a request that would otherwise wait for the held one ever reaches this.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Holds the one request that asks for it at its first write: the endpoint has read its data and
    /// the answer is not stored yet.
    /// </summary>
    private sealed class Gate(string header = Gate.Header) : IStartupFilter
    {
        public const string Header = "X-Test-Hold";
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Held => _held.Task;

        /// <summary>The held request is over, and every callback the cache put on it has run.</summary>
        public Task Done => _done.Task;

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
                if (context.Request.Headers.ContainsKey(header))
                {
                    // Registered first, so it runs after the callbacks registered later.
                    context.Response.OnCompleted(() =>
                    {
                        _done.TrySetResult();
                        return Task.CompletedTask;
                    });
                    context.Response.Body = new HeldStream(context.Response.Body, this);
                }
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

    /// <summary>
    /// For each request that asks for it, says when the cache was asked for its page and had none,
    /// and when the request first stopped to wait.
    /// </summary>
    /// <remarks>
    /// Stopping alone is not enough. Requests that look a page up together share one lookup, and one
    /// waiting on that has not joined the read it is meant to wait for.
    /// </remarks>
    private sealed class Arrivals : IStartupFilter
    {
        public const string Header = "X-Test-Arrive";
        private readonly AsyncLocal<bool> _asked = new();

        public SemaphoreSlim Missed { get; } = new(0);

        public SemaphoreSlim Waiting { get; } = new(0);

        public void Wrap(IServiceCollection services)
        {
            var registered = services.Last(d => d.ServiceType == typeof(IOutputCacheStore) && !d.IsKeyedService);
            services.Remove(registered);
            services.AddSingleton<IOutputCacheStore>(provider =>
                new Store((IOutputCacheStore)registered.ImplementationFactory!(provider), this));
        }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, pipeline) =>
            {
                var asked = context.Request.Headers.ContainsKey(Header);
                _asked.Value = asked;
                var running = pipeline();
                if (asked)
                    Waiting.Release();
                await running;
            });
            next(app);
        };

        private sealed class Store(IOutputCacheStore inner, Arrivals arrivals) : IOutputCacheStore
        {
            public async ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
            {
                var found = await inner.GetAsync(key, cancellationToken);
                if (found is null && arrivals._asked.Value)
                    arrivals.Missed.Release();
                return found;
            }

            public ValueTask SetAsync(
                string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken) =>
                inner.SetAsync(key, value, tags, validFor, cancellationToken);

            public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken) =>
                inner.EvictByTagAsync(tag, cancellationToken);
        }
    }

    private async Task<(Host Host, Gate Gate, string Tenant, string Type)> GatedAsync(params IStartupFilter[] more)
    {
        // The private site answer is kept, so a later request reaches the output cache without waiting.
        var cached = Cached(("Delivery:PrivateSite:CacheSeconds", "3600"));
        var gate = new Gate();
        var factory = cached.Factory.WithWebHostBuilder(b =>
        {
            b.ConfigureServices(s =>
            {
                foreach (var filter in more.Prepend(gate))
                    s.AddSingleton(filter);
            });
            foreach (var arrivals in more.OfType<Arrivals>())
                b.ConfigureTestServices(arrivals.Wrap);
        });
        var shaped = cached with { Factory = factory };
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(shaped, tenant, type);
        return (shaped, gate, tenant, type);
    }

    private static async Task<string> HeldReadAsync(HttpClient client, string url, string header = Gate.Header)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(header, "1");
        var response = await client.SendAsync(request, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    [Fact]
    public async Task A_read_that_overlaps_a_publish_is_not_kept()
    {
        var (host, gate, tenant, type) = await GatedAsync();
        await using var factory = host.Factory;
        var id = await EntryAsync(host, tenant, type, "raced", "before-publish");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}/raced";

        var held = HeldReadAsync(client, url);
        await gate.Held.WaitAsync(Bound, Ct);
        await EntryAsync(host, tenant, type, "raced", "after-publish", id: id);
        gate.Release();
        (await held).Should().Contain("before-publish", "the control: the held read loaded its data before the publish");
        await gate.Done.WaitAsync(Bound, Ct);

        (await BodyAsync(client, url)).Should().Contain("after-publish");
        host.Logger.Commands.Clear();
        (await BodyAsync(client, url)).Should().Contain("after-publish");
        Reads(host, type).Should().Be(0, "once the overlapping read is over, reads are cached again");
    }

    [Fact]
    public async Task A_read_that_starts_after_a_publish_is_not_handed_an_older_reads_answer()
    {
        var (host, gate, tenant, type) = await GatedAsync();
        await using var factory = host.Factory;
        var id = await EntryAsync(host, tenant, type, "waited", "before-publish");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}/waited";

        var held = HeldReadAsync(client, url);
        await gate.Held.WaitAsync(Bound, Ct);
        await EntryAsync(host, tenant, type, "waited", "after-publish", id: id);
        var later = BodyAsync(client, url);
        await Task.WhenAny(later, Task.Delay(Bound, Ct));
        gate.Release();

        (await later).Should().Contain("after-publish", "a read that starts after the publish never gets the older answer");
        await held;
        await gate.Done.WaitAsync(Bound, Ct);
        (await BodyAsync(client, url)).Should().Contain("after-publish", "the older read did not put its answer back");
    }

    [Fact]
    public async Task Later_reads_share_one_answer_while_an_older_read_is_held_and_then_use_the_plain_key()
    {
        var (host, gate, tenant, type) = await GatedAsync();
        await using var factory = host.Factory;
        var id = await EntryAsync(host, tenant, type, "shared", "before-publish");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}/shared";

        var held = HeldReadAsync(client, url);
        await gate.Held.WaitAsync(Bound, Ct);
        await EntryAsync(host, tenant, type, "shared", "after-publish", id: id);
        host.Logger.Commands.Clear();

        (await BodyAsync(client, url).WaitAsync(Bound, Ct)).Should().Contain("after-publish");
        var once = Reads(host, type);
        once.Should().BePositive("the control: the first read after the publish ran the endpoint");
        (await BodyAsync(client, url).WaitAsync(Bound, Ct)).Should().Contain("after-publish");
        Reads(host, type).Should().Be(once, "the second is answered from the cache while the older read is held");

        gate.Release();
        (await held).Should().Contain("before-publish");
        await gate.Done.WaitAsync(Bound, Ct);

        host.Logger.Commands.Clear();
        (await BodyAsync(client, url)).Should().Contain("after-publish");
        Reads(host, type).Should().BePositive("reads are back on the plain key, which the older read did not fill");
        host.Logger.Commands.Clear();
        (await BodyAsync(client, url)).Should().Contain("after-publish");
        Reads(host, type).Should().Be(0);
    }

    [Fact]
    public async Task Concurrent_reads_after_a_publish_run_the_endpoint_once_while_an_older_read_is_held()
    {
        var leading = new Gate("X-Test-Lead");
        var waiting = new Arrivals();
        var (host, gate, tenant, type) = await GatedAsync(leading, waiting);
        await using var factory = host.Factory;
        var id = await EntryAsync(host, tenant, type, "crowd", "before-publish");
        using var client = In(host, tenant);
        using var others = In(host, tenant);
        others.DefaultRequestHeaders.Add(Arrivals.Header, "1");
        var url = $"/api/public/{type}/crowd";

        var held = HeldReadAsync(client, url);
        await gate.Held.WaitAsync(Bound, Ct);
        await EntryAsync(host, tenant, type, "crowd", "after-publish", id: id);
        host.Logger.Commands.Clear();

        var first = HeldReadAsync(client, url, "X-Test-Lead");
        await leading.Held.WaitAsync(Bound, Ct);
        var once = Reads(host, type);
        once.Should().BePositive();
        // One at a time, so each makes its own lookup and then waits on the first read itself.
        var followers = new List<Task<string>>();
        for (var i = 0; i < 3; i++)
        {
            followers.Add(BodyAsync(others, url));
            (await waiting.Missed.WaitAsync(Bound, Ct)).Should().BeTrue("the control: it looked the page up and had none");
            (await waiting.Waiting.WaitAsync(Bound, Ct)).Should().BeTrue("the control: it is waiting");
        }
        leading.Release();

        var answers = await Task.WhenAll([first, .. followers]).WaitAsync(Bound, Ct);
        answers.Should().HaveCount(4).And.OnlyContain(body => body.Contains("after-publish"));
        Reads(host, type).Should().Be(once, "the three others waited for the first one's answer");

        gate.Release();
        await held;
    }

    [Fact]
    public async Task A_second_publish_while_an_older_read_is_held_shows_on_the_next_read()
    {
        var (host, gate, tenant, type) = await GatedAsync();
        await using var factory = host.Factory;
        var id = await EntryAsync(host, tenant, type, "twice", "before-publish");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}/twice";

        var held = HeldReadAsync(client, url);
        await gate.Held.WaitAsync(Bound, Ct);
        await EntryAsync(host, tenant, type, "twice", "second-version", id: id);
        (await BodyAsync(client, url).WaitAsync(Bound, Ct)).Should().Contain("second-version");
        await EntryAsync(host, tenant, type, "twice", "third-version", id: id);

        (await BodyAsync(client, url).WaitAsync(Bound, Ct)).Should().Contain("third-version");
        host.Logger.Commands.Clear();
        (await BodyAsync(client, url).WaitAsync(Bound, Ct)).Should().Contain("third-version");
        Reads(host, type).Should().Be(0, "the newest answer is shared too");

        gate.Release();
        await held;
    }

    [Fact]
    public async Task A_read_after_a_second_publish_does_not_wait_for_one_that_began_after_the_first()
    {
        var leading = new Gate("X-Test-Lead");
        var (host, gate, tenant, type) = await GatedAsync(leading);
        await using var factory = host.Factory;
        var id = await EntryAsync(host, tenant, type, "between", "before-publish");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}/between";

        var held = HeldReadAsync(client, url);
        await gate.Held.WaitAsync(Bound, Ct);
        await EntryAsync(host, tenant, type, "between", "second-version", id: id);
        var between = HeldReadAsync(client, url, "X-Test-Lead");
        await leading.Held.WaitAsync(Bound, Ct);
        await EntryAsync(host, tenant, type, "between", "third-version", id: id);

        var later = BodyAsync(client, url);
        await Task.WhenAny(later, Task.Delay(Bound, Ct));
        gate.Release();
        leading.Release();

        (await later).Should().Contain("third-version");
        (await between).Should().Contain("second-version", "the control: it was still running at the second publish");
        await held;
    }

    /// <summary>Holds the eviction of one tenant's pages, before anything is removed, until released.</summary>
    private sealed class HeldEviction
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _prefix;

        public Task Reached => _reached.Task;

        public void Hold(string tenant) => _prefix = DeliveryCache.TenantTag(tenant);

        public void Release() => _released.TrySetResult();

        public void Wrap(IServiceCollection services)
        {
            var registered = services.Last(d => d.ServiceType == typeof(IOutputCacheStore) && !d.IsKeyedService);
            services.Remove(registered);
            services.AddSingleton<IOutputCacheStore>(provider =>
                new Store((IOutputCacheStore)registered.ImplementationFactory!(provider), this));
        }

        private sealed class Store(IOutputCacheStore inner, HeldEviction held) : IOutputCacheStore
        {
            public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
                inner.GetAsync(key, cancellationToken);

            public ValueTask SetAsync(
                string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken) =>
                inner.SetAsync(key, value, tags, validFor, cancellationToken);

            public async ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
            {
                if (held._prefix is { } prefix && tag.StartsWith(prefix, StringComparison.Ordinal))
                {
                    held._reached.TrySetResult();
                    await held._released.Task;
                }

                await inner.EvictByTagAsync(tag, cancellationToken);
            }
        }
    }

    /// <summary>Publishes through the content writer, so the commit carries the event the stream reads.</summary>
    private static async Task<Guid> PublishNewAsync(Host host, string tenant, string type, string slug, string marker)
    {
        using var scope = host.Factory.Services.CreateScopeForTenant(tenant);
        var id = Guid.NewGuid();
        var created = new barakoCMS.Events.ContentCreated(
            id, type,
            new Dictionary<string, object> { ["Title"] = marker, ["Slug"] = slug, ["Body"] = marker },
            ContentStatus.Published, Guid.NewGuid(), marker, SensitivityLevel.Public, DateTime.UtcNow);
        await scope.ServiceProvider.GetRequiredService<barakoCMS.Core.Interfaces.IContentWriter>().CreateAsync(created, Ct);
        await scope.ServiceProvider.GetRequiredService<IDocumentSession>().SaveChangesAsync(Ct);
        return id;
    }

    [Fact]
    public async Task A_change_event_is_not_sent_before_the_cached_pages_are_evicted()
    {
        var cached = Cached(("Delivery:Events:Enabled", "true"));
        var eviction = new HeldEviction();
        await using var factory = cached.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(eviction.Wrap));
        var host = cached with { Factory = factory };
        var tenant = await TenantAsync();
        var type = $"rsp{Guid.NewGuid():n}"[..12];
        await DefineAsync(host, tenant, type);
        await EntryAsync(host, tenant, type, "first", "first-marker");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}";
        (await BodyAsync(client, url)).Should().Contain("first-marker");
        using var subscription = factory.Services
            .GetRequiredService<barakoCMS.Features.Public.Events.ContentChangeBroadcaster>()
            .TrySubscribe(tenant, [type], "evict-order", 1000, 0, out _)!;

        eviction.Hold(tenant);
        var publishing = PublishNewAsync(host, tenant, type, "second", "second-marker");
        try
        {
            await await Task.WhenAny(eviction.Reached, publishing).WaitAsync(Bound, Ct);
            eviction.Reached.IsCompleted.Should().BeTrue("the control: the publish evicts this tenant's pages");
            (await BodyAsync(client, url)).Should().NotContain("second-marker", "the control: the old page is still cached");
            var announced = subscription.Reader.TryPeek(out _);
            announced.Should().BeFalse("a client told now would refetch and be answered with the old page");
        }
        finally
        {
            eviction.Release();
            // WhenAny does not throw, so a failed publish cannot replace the assertion that got us here.
            await Task.WhenAny(publishing.WaitAsync(Bound, Ct));
        }

        var change = await subscription.Reader.ReadAsync(Ct).AsTask().WaitAsync(Bound, Ct);
        var refetched = await BodyAsync(client, url);

        change.Id.Should().Be(await publishing);
        refetched.Should().Contain("second-marker");
    }

    [Fact]
    public void The_eviction_listener_runs_before_the_listeners_that_tell_clients()
    {
        var order = Cached().Factory.Services.GetRequiredService<StoreOptions>()
            .Listeners.Select(listener => listener.GetType()).ToList();

        var eviction = order.IndexOf(typeof(DeliveryResponseCacheListener));
        var stream = order.IndexOf(typeof(barakoCMS.Features.Public.Events.ContentChangeListener));
        var realtime = order.IndexOf(typeof(barakoCMS.Infrastructure.Realtime.RealtimeEventListener));

        eviction.Should().NotBe(-1, "the control: the response cache is on");
        stream.Should().BeGreaterThan(eviction, "the change stream must not go out before the pages are dropped");
        realtime.Should().BeGreaterThan(eviction, "a realtime notice must not go out before the pages are dropped");
    }

    [Fact]
    public async Task A_read_made_during_a_batch_is_not_kept_after_the_batch_commits()
    {
        var (host, gate, tenant, type) = await GatedAsync();
        await using var factory = host.Factory;
        var id = await EntryAsync(host, tenant, type, "batched", "before-batch");
        using var client = In(host, tenant);
        var url = $"/api/public/{type}/batched";
        var held = Task.FromResult(string.Empty);

        using (var scope = host.Factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Slug = tenant;
            var runner = scope.ServiceProvider.GetRequiredService<IContentBatchRunner>();
            await runner.RunAsync<bool>(async (services, ct) =>
            {
                var session = services.GetRequiredService<IDocumentSession>();
                var content = await session.LoadAsync<Content>(id, ct);
                content!.Data["Title"] = "after-batch";
                content.Data["Body"] = "after-batch";
                session.Store(content);
                await session.SaveChangesAsync(ct);

                held = HeldReadAsync(client, url);
                await gate.Held.WaitAsync(Bound, ct);
                return new ContentBatchOutcome<bool>(true, Commit: true);
            }, Ct);
        }
        gate.Release();
        (await held).Should().Contain("before-batch", "the control: the batch had not committed when this read loaded");
        await gate.Done.WaitAsync(Bound, Ct);

        (await BodyAsync(client, url)).Should().Contain("after-batch");
    }

    [Fact]
    public async Task A_redirect_changed_while_it_was_being_read_is_not_kept()
    {
        var (host, gate, tenant, _) = await GatedAsync();
        await using var factory = host.Factory;
        var redirect = new UrlRedirect { Id = Guid.NewGuid(), FromPath = "/old", ToPath = "/before-change" };
        await using (var session = host.Store.LightweightSession(tenant))
        {
            session.Store(redirect);
            await session.SaveChangesAsync(Ct);
        }
        using var client = In(host, tenant);
        const string url = "/api/public/redirects/resolve?path=/old";

        var held = HeldReadAsync(client, url);
        await gate.Held.WaitAsync(Bound, Ct);
        await using (var session = host.Store.LightweightSession(tenant))
        {
            redirect.ToPath = "/after-change";
            session.Store(redirect);
            await session.SaveChangesAsync(Ct);
        }
        gate.Release();
        (await held).Should().Contain("/before-change");
        await gate.Done.WaitAsync(Bound, Ct);

        (await BodyAsync(client, url)).Should().Contain("/after-change");
    }
}
