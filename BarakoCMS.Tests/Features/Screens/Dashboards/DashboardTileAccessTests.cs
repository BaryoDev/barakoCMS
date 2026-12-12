using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using barakoCMS.Infrastructure.Security;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>Who may fetch a tile's data, and how often: the same people as the screen, a limit of its own for each user (#1202).</summary>
[Collection("Integration1")]
public class DashboardTileAccessTests(IntegrationTestFixture fixture)
{
    private readonly TileKit _tiles = new(fixture);

    /// <summary>The owner's number, written here and not read from the code, so a change to the code's constant fails these tests.</summary>
    private const int OwnerLimit = 60;

    private static readonly Microsoft.AspNetCore.Http.Endpoint Route = new(
        _ => Task.CompletedTask,
        new EndpointMetadataCollection(new EnableRateLimitingAttribute(RateLimitSetup.ScreenTileDataPolicy)),
        "screen-tile-data");

    private static HttpContext Request(Guid user)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(RateLimitAfterAuthentication.UserClaim, user.ToString())], "test")),
        };
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(Route);
        return context;
    }

    [Fact]
    public async Task A_caller_not_on_the_dashboard_gets_the_same_404_as_a_missing_slug_and_a_missing_tile()
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 10));
        var listed = await _tiles.ViewerAsync(shop);
        var unlisted = await _tiles.ViewerAsync(shop);
        var query = await _tiles.QueryAsync(shop, Measures());
        var slug = await _tiles.SaveAsync(shop, [listed.Role.Name], [Number("paid", query)]);
        var list = ScreenKit.Slug("list");
        (await ScreenKit.SaveAsync(shop.Manager, ScreenKit.Screen(list, shop.Type.Name, ["Title"], [listed.Role.Name]))).StatusCode.Should().Be(HttpStatusCode.OK);

        var control = await FetchAsync(listed.Client, Url(slug, "paid"));
        var hidden = await FetchAsync(unlisted.Client, Url(slug, "paid"));
        var manager = await FetchAsync(shop.Manager, Url(slug, "paid"));
        var missingSlug = await FetchAsync(unlisted.Client, Url(NewSlug(), "paid"));
        var missingTile = await FetchAsync(listed.Client, Url(slug, "nope"));
        var notADashboard = await FetchAsync(listed.Client, Url(list, "paid"));

        control.Status.Should().Be(HttpStatusCode.OK, "the control: a listed caller is served");
        foreach (var refused in new[] { hidden, manager, missingSlug, missingTile, notADashboard })
        {
            refused.Status.Should().Be(HttpStatusCode.NotFound);
            refused.Text.Should().Be(missingSlug.Text, "every cause answers the body of a slug that is not there");
        }
    }

    [Fact]
    public async Task An_api_key_and_a_service_principal_key_are_refused()
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 10));
        var viewer = await _tiles.ViewerAsync(shop);
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name], [Number("paid", await _tiles.QueryAsync(shop, Measures()))]);
        var principal = await _tiles.Screens.PrincipalAsync(shop.Tenant, viewer.Role);
        var key = await _tiles.ApiKeyAsync(shop.Tenant);

        var control = await FetchAsync(viewer.Client, Url(slug, "paid"));
        var asPrincipal = await FetchAsync(principal, Url(slug, "paid"));
        var asKey = await FetchAsync(key, Url(slug, "paid"));

        control.Status.Should().Be(HttpStatusCode.OK, control.Text);
        foreach (var refused in new[] { asPrincipal, asKey })
        {
            refused.Status.Should().Be(HttpStatusCode.Forbidden, "a key that is valid reaches the scope check, which is the 403 every screen route gives (a key with no owner is a 401 first)");
            refused.Text.Should().Contain("limited to the content API", "the key scope check refuses it, before the route runs");
        }
    }

    [Fact]
    public async Task A_caller_who_is_not_signed_in_gets_401()
    {
        var shop = await _tiles.ShopAsync();
        var viewer = await _tiles.ViewerAsync(shop);
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name], [Number("paid", await _tiles.QueryAsync(shop, Measures()))]);

        var anonymous = await FetchAsync(fixture.CreateClient(), Url(slug, "paid"));
        var control = await FetchAsync(viewer.Client, Url(slug, "paid"));

        anonymous.Status.Should().Be(HttpStatusCode.Unauthorized);
        control.Status.Should().NotBe(HttpStatusCode.Unauthorized, "the control");
    }

    [Fact]
    public void The_route_carries_the_policy_and_the_window_is_60_a_minute_with_no_queue()
    {
        var routes = fixture.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.TrimStart('/') == "api/screens/{slug}/tiles/{tile}/data")
            .ToList();

        routes.Should().ContainSingle().Which.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName.Should().Be(RateLimitSetup.ScreenTileDataPolicy);
        RateLimitSetup.ScreenTileDataPolicy.Should().Be("screen-tile-data");
        RateLimitSetup.ScreenTileData.Should().Be(new RateLimitWindow(60, 60, 0));
    }

    [Fact]
    public async Task A_user_past_the_window_is_refused_and_another_user_is_not()
    {
        var passed = 0;
        var middleware = new RateLimitAfterAuthentication(
            _ => { passed++; return Task.CompletedTask; },
            new ConfigurationBuilder().Build(),
            Mock.Of<IHostApplicationLifetime>(l => l.ApplicationStopped == CancellationToken.None));

        var first = Guid.NewGuid();
        for (var i = 0; i < OwnerLimit; i++)
        {
            await middleware.InvokeAsync(Request(first));
        }

        var refused = Request(first);
        await middleware.InvokeAsync(refused);
        var other = Request(Guid.NewGuid());
        await middleware.InvokeAsync(other);

        passed.Should().Be(OwnerLimit + 1, "the sixty and the other user's one, and not the 61st of the first");
        refused.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        other.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task The_tile_route_counts_per_user_and_the_61st_in_a_minute_is_429_and_another_user_is_not_limited()
    {
        var shop = await _tiles.ShopAsync();
        var busy = await _tiles.ViewerAsync(shop);
        var calm = await _tiles.ViewerAsync(shop);
        var url = Url(NewSlug(), "paid");

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < OwnerLimit + 1; i++)
        {
            statuses.Add((await FetchAsync(busy.Client, url)).Status);
        }

        var other = await FetchAsync(calm.Client, url);

        statuses.Take(OwnerLimit).Should().OnlyContain(s => s == HttpStatusCode.NotFound);
        statuses.Last().Should().Be(HttpStatusCode.TooManyRequests);
        other.Status.Should().Be(HttpStatusCode.NotFound, "another user has a bucket of their own");
    }
}
