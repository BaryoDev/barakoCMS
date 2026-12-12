using System.Net;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>The cap on how many tile fetches run at once covers a tile a module's source feeds, on a real host (#1202, #1636).</summary>
[Collection("Integration1")]
public class DashboardModuleTileConcurrencyTests(IntegrationTestFixture fixture)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly ModuleTileKit _kit = new(fixture);

    [Fact]
    public async Task A_caller_who_leaves_keeps_the_place_until_the_source_ends_so_leaving_and_fetching_again_cannot_pile_up_runs()
    {
        var shop = await _kit.Tiles.ShopAsync();
        var probe = ShopProbe.New(out var key);
        var manager = await _kit.ManagerAsync(shop);
        var viewer = await _kit.ViewerAsync(shop);
        var slug = NewSlug();
        var saved = await TrySaveAsync(manager, Dashboard(slug, [viewer.Role.Name],
        [
            ModuleTileKit.Tile("gated", "number", "Shop.revenue", ModuleTileKit.SourceSettings(probe, key, ("mode", "gate"))),
            ModuleTileKit.Tile("quick", "number", "Shop.open", ModuleTileKit.SourceSettings(probe, key)),
        ]));
        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);

        for (var round = 0; round < 3; round++)
        {
            using var leaves = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var calls = Enumerable.Range(0, 16).Select(_ => viewer.Client.GetAsync(Url(slug, "gated"), leaves.Token)).ToList();
            if (round == 0)
            {
                await probe.FourRunning.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
            }

            await Task.Delay(300, TestContext.Current.CancellationToken);
            await leaves.CancelAsync();
            foreach (var call in calls)
            {
                try
                {
                    // A fetch the server had already refused (a 429) finished before the caller left, and is no error.
                    (await call).Dispose();
                }
                catch (OperationCanceledException)
                {
                    // The caller left.
                }
            }
        }

        var startedWhileHeld = probe.Calls;
        var maxWhileHeld = probe.MaxRunning;
        probe.Release.TrySetResult();
        var after = await FetchAsync(viewer.Client, Url(slug, "quick")).WaitAsync(Bound, TestContext.Current.CancellationToken);

        startedWhileHeld.Should().Be(4, "the four places stayed held by the running source after their callers left, so none of the 44 later fetches started it");
        maxWhileHeld.Should().Be(4);
        after.Status.Should().Be(HttpStatusCode.OK, "the places came back when the source ended: " + after.Text);
    }

    [Fact]
    public async Task At_most_four_source_fetches_of_one_user_run_at_once_twelve_wait_and_the_next_is_a_429()
    {
        var shop = await _kit.Tiles.ShopAsync();
        var probe = ShopProbe.New(out var key);
        var manager = await _kit.ManagerAsync(shop);
        var viewer = await _kit.ViewerAsync(shop);
        var slug = NewSlug();
        var saved = await TrySaveAsync(manager, Dashboard(
            slug, [viewer.Role.Name], [ModuleTileKit.Tile("gated", "number", "Shop.revenue", ModuleTileKit.SourceSettings(probe, key, ("mode", "gate")))]));
        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);

        var fetches = Enumerable.Range(0, 17).Select(_ => FetchAsync(viewer.Client, Url(slug, "gated"))).ToList();
        var first = await await Task.WhenAny(fetches).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await probe.FourRunning.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var runningNow = probe.Running;
        var answeredWhileHeld = fetches.Count(f => f.IsCompleted);
        probe.Release.TrySetResult();
        var all = await Task.WhenAll(fetches).WaitAsync(Bound, TestContext.Current.CancellationToken);

        first.Status.Should().Be(HttpStatusCode.TooManyRequests, "17 fetches: four run, twelve wait, and the seventeenth is over");
        first.Response.Headers.RetryAfter.Should().NotBeNull();
        runningNow.Should().Be(4);
        answeredWhileHeld.Should().Be(1, "the other sixteen are held by the source, four in it and twelve waiting");
        all.Count(a => a.Status == HttpStatusCode.OK).Should().Be(16);
        probe.MaxRunning.Should().Be(4, "the source never ran more than four at once");
        probe.Calls.Should().Be(16, "the refused fetch never reached the source");
    }
}
