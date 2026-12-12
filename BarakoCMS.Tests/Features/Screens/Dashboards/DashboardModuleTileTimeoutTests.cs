using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Features.Screens;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>
/// A tile source that takes too long, ignores its token or blocks: what the caller is told, and that the fetch's place under the cap
/// is kept until the source has really ended (#1202, slice 2c). The host here gives a source a third of a second, not 30.
/// </summary>
[Collection("Integration1")]
public class DashboardModuleTileTimeoutTests(IntegrationTestFixture fixture)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly ModuleTileKit _kit = new(fixture, services => services.AddSingleton(new ScreenTileSourceLimits(TimeSpan.FromMilliseconds(300))));

    private sealed record Scene(HttpClient Viewer, ShopProbe Probe, string Slug);

    private async Task<Scene> SceneAsync(params (string Name, string Mode)[] tiles)
    {
        var shop = await _kit.Tiles.ShopAsync();
        var probe = ShopProbe.New(out var key);
        var manager = await _kit.ManagerAsync(shop);
        var viewer = await _kit.ViewerAsync(shop);
        var slug = NewSlug();
        var saved = await TrySaveAsync(manager, Dashboard(
            slug, [viewer.Role.Name],
            [.. tiles.Select(t => ModuleTileKit.Tile(t.Name, "number", "Shop.revenue", ModuleTileKit.SourceSettings(probe, key, ("mode", t.Mode))))]));
        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        return new Scene(viewer.Client, probe, slug);
    }

    [Theory]
    [InlineData("hang")]
    [InlineData("deaf")]
    public async Task A_source_that_takes_too_long_is_answered_like_a_query_that_took_too_long(string mode)
    {
        var s = await SceneAsync(("slow", mode), ("fine", "normal"));

        var slow = await FetchAsync(s.Viewer, Url(s.Slug, "slow"));
        var fine = await FetchAsync(s.Viewer, Url(s.Slug, "fine"));
        s.Probe.Release.TrySetResult();

        slow.Status.Should().Be(HttpStatusCode.BadRequest, slow.Text);
        slow.Text.Should().Contain("took longer than 1 seconds").And.Contain("Narrow it with a filter or a date range.");
        slow.Text.Should().NotContain("Shop.");
        fine.Status.Should().Be(HttpStatusCode.OK, "the control: the same source answers a tile that is quick");
    }

    [Fact]
    public async Task A_source_that_ignores_its_token_keeps_the_fetch_cap_until_it_ends_and_frees_it_then()
    {
        var s = await SceneAsync(("held", "held"), ("quick", "normal"));

        var answered = new List<Got>();
        for (var i = 0; i < 4; i++)
        {
            answered.Add(await FetchAsync(s.Viewer, Url(s.Slug, "held")));
        }

        var stillRunning = s.Probe.Running;
        var waiting = Enumerable.Range(0, 13).Select(_ => FetchAsync(s.Viewer, Url(s.Slug, "quick"))).ToList();
        var first = await Task.WhenAny(waiting).WaitAsync(Bound, TestContext.Current.CancellationToken);
        var doneBeforeRelease = waiting.Count(w => w.IsCompleted);
        s.Probe.Release.TrySetResult();
        var all = await Task.WhenAll(waiting).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await s.Probe.Ended.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        answered.Should().HaveCount(4).And.OnlyContain(a => a.Status == HttpStatusCode.BadRequest, "each caller was told the time was up");
        stillRunning.Should().Be(4, "the four sources went on after their callers were answered");
        first.Result.Status.Should().Be(HttpStatusCode.TooManyRequests, "four places are held by running sources, twelve fetches wait, and the next is refused");
        first.Result.Response.Headers.RetryAfter.Should().NotBeNull();
        doneBeforeRelease.Should().Be(1, "nothing else could be answered while the four sources held their places");
        all.Count(a => a.Status == HttpStatusCode.OK).Should().Be(12, "the twelve that waited ran once the sources ended and gave their places back");
        s.Probe.LateError.Should().BeNull("the source kept its own scope, so a service it was made with still worked after the request ended");
        s.Probe.LateRead.Should().BeTrue();
    }

    [Fact]
    public async Task A_source_that_blocks_before_its_first_await_is_answered_within_the_timeout()
    {
        var s = await SceneAsync(("blocked", "block"));

        var watch = Stopwatch.StartNew();
        var got = await FetchAsync(s.Viewer, Url(s.Slug, "blocked"));
        watch.Stop();
        s.Probe.Release.TrySetResult();

        got.Status.Should().Be(HttpStatusCode.BadRequest, got.Text);
        got.Text.Should().Contain("took longer than");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the source blocks for up to 20 seconds, and the answer does not wait for it");
    }
}
