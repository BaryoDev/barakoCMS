using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Features.Screens;
using barakoCMS.Features.Screens.Tile;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>
/// A tile source that takes too long, ignores its token or blocks: what the caller is told, and what a source with runs still going does to its own tiles and to no others (#1202). The host here gives a source a third of a second, not 30.
/// </summary>
[Collection("Integration1")]
public class DashboardModuleTileTimeoutTests(IntegrationTestFixture fixture)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly ModuleTileKit _kit = new(fixture, services => services.AddSingleton(new ScreenTileSourceLimits(TimeSpan.FromMilliseconds(300))));

    private sealed record Scene(HttpClient Viewer, HttpClient OtherUser, ShopProbe Probe, string Slug);

    private static (string Name, string Mode, string Source) T(string name, string mode, string source = "Shop.revenue") => (name, mode, source);

    private async Task<Scene> SceneAsync(params (string Name, string Mode, string Source)[] tiles)
    {
        var shop = await _kit.Tiles.ShopAsync();
        var probe = ShopProbe.New(out var key);
        var manager = await _kit.ManagerAsync(shop);
        var viewer = await _kit.ViewerAsync(shop);
        var slug = NewSlug();
        var saved = await TrySaveAsync(manager, Dashboard(
            slug, [viewer.Role.Name],
            [.. tiles.Select(t => ModuleTileKit.Tile(t.Name, "number", t.Source, ModuleTileKit.SourceSettings(probe, key, ("mode", t.Mode))))]));
        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        return new Scene(viewer.Client, await _kit.MemberAsync(shop.Tenant, viewer.Role.Id), probe, slug);
    }

    /// <summary>Fetches the tile four times, one after the other, so a source that does not end has four runs still going.</summary>
    private static async Task<List<Got>> FourTimeoutsAsync(Scene s, string tile)
    {
        var answered = new List<Got>();
        for (var i = 0; i < 4; i++)
        {
            answered.Add(await FetchAsync(s.Viewer, Url(s.Slug, tile)));
        }

        return answered;
    }

    [Theory]
    [InlineData("hang")]
    [InlineData("deaf")]
    public async Task A_source_that_takes_too_long_is_answered_like_a_query_that_took_too_long(string mode)
    {
        var s = await SceneAsync(T("slow", mode), T("fine", "normal", "Shop.open"));

        var slow = await FetchAsync(s.Viewer, Url(s.Slug, "slow"));
        var fine = await FetchAsync(s.Viewer, Url(s.Slug, "fine"));
        s.Probe.Release.TrySetResult();

        slow.Status.Should().Be(HttpStatusCode.BadRequest, slow.Text);
        slow.Text.Should().Contain("took longer than 1 seconds").And.Contain("Narrow it with a filter or a date range.");
        slow.Text.Should().NotContain("Shop.");
        fine.Status.Should().Be(HttpStatusCode.OK, "the control: another source answers a tile that is quick");
    }

    [Fact]
    public async Task A_source_that_never_ends_holds_no_place_so_other_tiles_and_other_users_are_answered()
    {
        var s = await SceneAsync(T("held", "held"), T("other", "normal", "Shop.open"));

        var answered = await FourTimeoutsAsync(s, "held");
        var crowd = await Task.WhenAll(Enumerable.Range(0, 13).Select(_ => FetchAsync(s.Viewer, Url(s.Slug, "other"))))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        var otherUser = await FetchAsync(s.OtherUser, Url(s.Slug, "other"));
        var strays = _kit.Strays.Count("Shop.revenue");
        s.Probe.Release.TrySetResult();
        await s.Probe.Ended.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        answered.Should().OnlyContain(a => a.Status == HttpStatusCode.BadRequest, "each caller was told the time was up");
        strays.Should().Be(4, "the four sources went on after their callers were answered");
        crowd.Should().OnlyContain(c => c.Status == HttpStatusCode.OK, "no place was kept, so thirteen fetches of another source are not queued or refused");
        otherUser.Status.Should().Be(HttpStatusCode.OK);
        s.Probe.LateError.Should().BeNull("the source kept its own scope, so a service it was made with still worked after the request ended");
        s.Probe.LateRead.Should().BeTrue();
    }

    [Fact]
    public async Task A_source_with_four_runs_still_going_is_refused_at_once_and_is_not_asked()
    {
        var s = await SceneAsync(T("held", "held"), T("quick", "normal"), T("other", "normal", "Shop.open"));

        var answered = await FourTimeoutsAsync(s, "held");
        var callsBefore = s.Probe.Calls;
        var fifth = await FetchAsync(s.Viewer, Url(s.Slug, "held"));
        var quick = await FetchAsync(s.Viewer, Url(s.Slug, "quick"));
        var callsAfterRefused = s.Probe.Calls;
        var other = await FetchAsync(s.Viewer, Url(s.Slug, "other"));
        s.Probe.Release.TrySetResult();

        answered.Should().OnlyContain(a => a.Status == HttpStatusCode.BadRequest);
        callsBefore.Should().Be(4);
        fifth.Status.Should().Be(HttpStatusCode.InternalServerError, fifth.Text);
        fifth.Text.Should().Contain(TileMessages.SourceFailed).And.NotContain("Shop.");
        quick.Status.Should().Be(HttpStatusCode.InternalServerError, "the count is for the source, so another tile of it is refused too");
        callsAfterRefused.Should().Be(4, "the refused fetches never started the source");
        other.Status.Should().Be(HttpStatusCode.OK, "another source is not touched");
    }

    [Fact]
    public async Task The_count_of_a_source_drops_when_a_run_ends_even_when_it_ends_with_an_error_and_the_source_runs_again()
    {
        var s = await SceneAsync(T("late", "late"), T("quick", "normal"));
        var zero = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _kit.Strays.Changed += (name, count) =>
        {
            if (name == "Shop.revenue" && count == 0)
            {
                zero.TrySetResult();
            }
        };

        await FourTimeoutsAsync(s, "late");
        var refused = await FetchAsync(s.Viewer, Url(s.Slug, "quick"));
        s.Probe.Release.TrySetResult();
        await zero.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var again = await FetchAsync(s.Viewer, Url(s.Slug, "quick"));

        refused.Status.Should().Be(HttpStatusCode.InternalServerError);
        _kit.Strays.Count("Shop.revenue").Should().Be(0);
        again.Status.Should().Be(HttpStatusCode.OK, again.Text);
    }

    [Fact]
    public async Task A_source_is_made_in_a_scope_of_its_own_so_a_service_it_holds_is_not_disposed_with_the_request()
    {
        var s = await SceneAsync(T("scoped", "normal", "Shop.scoped"), T("quick", "normal", "Shop.open"));

        var timedOut = await FetchAsync(s.Viewer, Url(s.Slug, "scoped"));
        // A second request on the same host, so the first has finished and its scope is closed.
        var next = await FetchAsync(s.Viewer, Url(s.Slug, "quick"));
        s.Probe.Release.TrySetResult();
        await s.Probe.ScopedDone.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        timedOut.Status.Should().Be(HttpStatusCode.BadRequest, timedOut.Text);
        next.Status.Should().Be(HttpStatusCode.OK, next.Text);
        s.Probe.ScopedDisposedLate.Should().BeFalse("the source's scope lasts until its task ends, and the request's scope was closed long before");
    }

    [Fact]
    public async Task Places_held_for_callers_who_left_come_back_when_the_limit_passes_though_the_sources_never_end()
    {
        var s = await SceneAsync(T("held", "held"), T("other", "normal", "Shop.open"));
        using var leaves = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var calls = Enumerable.Range(0, 4).Select(_ => s.Viewer.GetAsync(Url(s.Slug, "held"), leaves.Token)).ToList();
        await s.Probe.FourRunning.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await leaves.CancelAsync();
        foreach (var call in calls)
        {
            try
            {
                (await call).Dispose();
            }
            catch (OperationCanceledException)
            {
                // The caller left.
            }
        }

        // All four places of the user are held by sources that never end. This waits for one, which comes back when the limit passes.
        var other = await FetchAsync(s.Viewer, Url(s.Slug, "other")).WaitAsync(Bound, TestContext.Current.CancellationToken);
        var strays = _kit.Strays.Count("Shop.revenue");
        s.Probe.Release.TrySetResult();

        other.Status.Should().Be(HttpStatusCode.OK, other.Text);
        strays.Should().Be(ScreenLimits.TileSourceStraysPerTenant, "the four runs went past the limit and are counted as strays, and no longer hold places");
    }

    [Fact]
    public async Task A_tenant_with_four_runs_still_going_is_refused_while_another_tenant_is_served()
    {
        var a = await SceneAsync(T("held", "held"), T("quick", "normal"));
        var b = await SceneAsync(T("quick", "normal"));

        await FourTimeoutsAsync(a, "held");
        var refused = await FetchAsync(a.Viewer, Url(a.Slug, "quick"));
        var served = await FetchAsync(b.Viewer, Url(b.Slug, "quick"));
        a.Probe.Release.TrySetResult();

        refused.Status.Should().Be(HttpStatusCode.InternalServerError, "the tenant has used its four");
        served.Status.Should().Be(HttpStatusCode.OK, "the same source is still there for a tenant that has none going: " + served.Text);
        b.Probe.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_host_with_sixteen_runs_of_a_source_still_going_refuses_every_tenant_for_it()
    {
        var full = new List<Scene>();
        for (var i = 0; i < 4; i++)
        {
            var scene = await SceneAsync(T("held", "held"));
            await FourTimeoutsAsync(scene, "held");
            full.Add(scene);
        }

        var last = await SceneAsync(T("quick", "normal"), T("other", "normal", "Shop.open"));
        var refused = await FetchAsync(last.Viewer, Url(last.Slug, "quick"));
        var callsAfterRefused = last.Probe.Calls;
        var other = await FetchAsync(last.Viewer, Url(last.Slug, "other"));
        full.ForEach(f => f.Probe.Release.TrySetResult());

        _kit.Strays.Count("Shop.revenue").Should().BeLessThanOrEqualTo(16);
        refused.Status.Should().Be(HttpStatusCode.InternalServerError, "four tenants hold sixteen, and a fifth is refused with none of its own");
        callsAfterRefused.Should().Be(0, "the source was not started");
        other.Status.Should().Be(HttpStatusCode.OK, "another source is not touched");
    }

    [Fact]
    public async Task A_source_that_blocks_before_its_first_await_is_answered_within_the_timeout()
    {
        var s = await SceneAsync(T("blocked", "block"));

        var watch = Stopwatch.StartNew();
        var got = await FetchAsync(s.Viewer, Url(s.Slug, "blocked"));
        watch.Stop();
        s.Probe.Release.TrySetResult();

        got.Status.Should().Be(HttpStatusCode.BadRequest, got.Text);
        got.Text.Should().Contain("took longer than");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the source blocks for up to 20 seconds, and the answer does not wait for it");
    }
}
