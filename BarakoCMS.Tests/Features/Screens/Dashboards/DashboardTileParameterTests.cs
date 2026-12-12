using System.Net;
using FluentAssertions;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>The days a person picks reach the tile's range at the fetch, and a bad one is a 400 that names the parameter and never repeats the value (#1202).</summary>
[Collection("Integration1")]
public class DashboardTileParameterTests(IntegrationTestFixture fixture)
{
    private readonly TileKit _tiles = new(fixture);

    private static DateTime At(int year, int month, int day) => new(year, month, day, 12, 0, 0, DateTimeKind.Utc);

    private sealed record Scene(Shop Shop, Viewer Viewer, string Dashboard);

    /// <summary>Entries of 1, 2 and 4 on 1 and 15 March and 2 April, and a dashboard whose tiles bind both days, the start, the end or neither.</summary>
    private async Task<Scene> SceneAsync(object[]? parameters = null)
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 1, "n", At(2026, 3, 1)), Row("a", 2, "n", At(2026, 3, 15)), Row("a", 4, "n", At(2026, 4, 2)));
        var viewer = await _tiles.ViewerAsync(shop);
        var query = await _tiles.QueryAsync(shop, Measures(), range: new QueryRange { Field = "Day" });
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name],
            [
                Number("both", query, "total", "start", "end"), Number("since", query, "total", "start"),
                Number("until", query, "total", bindTo: "end"), Number("plain", query),
            ],
            parameters ?? [Day("start"), Day("end")]);
        return new Scene(shop, viewer, slug);
    }

    private static Task<Got> FetchAsync(Scene s, string tile, string query = "") => TileKit.FetchAsync(s.Viewer.Client, Url(s.Dashboard, tile, query));

    [Fact]
    public async Task Parameter_values_move_the_range_and_a_tile_with_no_value_runs_its_saved_range()
    {
        var s = await SceneAsync();

        var march = await FetchAsync(s, "both", "?start=2026-03-01&end=2026-03-31");
        var from = await FetchAsync(s, "since", "?start=2026-03-10");
        var to = await FetchAsync(s, "until", "?end=2026-03-31");
        var plain = await FetchAsync(s, "plain");
        var unbound = await FetchAsync(s, "plain", "?start=2026-03-10&end=2026-03-11");
        var spaced = await FetchAsync(s, "since", "?start=%202026-03-10%20");
        var noValue = await FetchAsync(s, "both");

        Total(march.Json).Should().Be(3m, "the April entry is past the end");
        Total(from.Json).Should().Be(6m, "the 1 March entry is before the start");
        Total(to.Json).Should().Be(3m);
        Total(plain.Json).Should().Be(7m, "no parameter bound, so the saved range, which has no bounds");
        Total(unbound.Json).Should().Be(7m, "a tile that binds no parameter ignores the ones sent");
        Total(spaced.Json).Should().Be(6m, "the run route trims a day, and so does the tile");
        Total(noValue.Json).Should().Be(7m, "no value and no default leaves the saved range");
    }

    [Theory]
    [InlineData("2026-3-1")]
    [InlineData("0001-01-01")]
    [InlineData("9999-12-31")]
    [InlineData("2026-02-30")]
    [InlineData("%27%3Bdrop%20table%20x")]
    [InlineData("2026-03-01%3B")]
    [InlineData("%3Cscript%3E")]
    public async Task A_bad_day_is_a_400_that_names_the_parameter_and_does_not_repeat_the_value(string value)
    {
        var s = await SceneAsync();

        var bad = await FetchAsync(s, "since", $"?start={value}");
        var control = await FetchAsync(s, "since", "?start=2026-03-10");

        control.Status.Should().Be(HttpStatusCode.OK, "the control: a real day is taken");
        bad.Status.Should().Be(HttpStatusCode.BadRequest, bad.Text);
        bad.Text.Should().Contain("'start'").And.Contain("yyyy-MM-dd");
        var sent = Uri.UnescapeDataString(value);
        bad.Text.Should().NotContain(sent).And.NotContain(value, "the value the caller wrote is never echoed");
    }

    [Fact]
    public async Task A_name_sent_twice_and_a_start_after_the_end_are_a_400_naming_the_parameters()
    {
        var s = await SceneAsync();

        var twice = await FetchAsync(s, "since", "?start=2026-03-01&start=2026-03-02");
        var cased = await FetchAsync(s, "since", "?start=2026-03-01&START=2026-03-02");
        var after = await FetchAsync(s, "both", "?start=2026-04-01&end=2026-03-01");
        var same = await FetchAsync(s, "both", "?start=2026-03-15&end=2026-03-15");

        twice.Status.Should().Be(HttpStatusCode.BadRequest, twice.Text);
        twice.Text.Should().Contain("'start'").And.Contain("more than once");
        cased.Status.Should().Be(HttpStatusCode.BadRequest, "a name that differs only by case is the same name");
        after.Status.Should().Be(HttpStatusCode.BadRequest, after.Text);
        after.Text.Should().Contain("'start'").And.Contain("'end'");
        same.Status.Should().Be(HttpStatusCode.OK, "the same day for both is a one day range");
        Total(same.Json).Should().Be(2m);
    }

    [Fact]
    public async Task A_required_parameter_with_no_value_and_no_default_is_a_400_and_a_default_is_used_instead()
    {
        var required = await SceneAsync([Day("start", required: true), Day("end")]);
        var defaulted = await SceneAsync([Day("start", "2026-03-10", required: true), Day("end")]);

        var missing = await FetchAsync(required, "since");
        var blank = await FetchAsync(required, "since", "?start=");
        var given = await FetchAsync(required, "since", "?start=2026-03-10");
        var other = await FetchAsync(required, "until", "?end=2026-03-31");
        var usesDefault = await FetchAsync(defaulted, "since");
        var blankDefault = await FetchAsync(defaulted, "since", "?start=");
        var overridden = await FetchAsync(defaulted, "since", "?start=2026-04-01");

        missing.Status.Should().Be(HttpStatusCode.BadRequest, missing.Text);
        missing.Text.Should().Contain("'start'").And.Contain("required");
        blank.Status.Should().Be(HttpStatusCode.BadRequest, "a blank value is no value");
        Total(given.Json).Should().Be(6m);
        other.Status.Should().Be(HttpStatusCode.OK, "a required parameter this tile does not bind is not this tile's to check");
        Total(usesDefault.Json).Should().Be(6m, "the default stands in for the missing day");
        Total(blankDefault.Json).Should().Be(6m);
        Total(overridden.Json).Should().Be(4m, "a value sent wins over the default");
    }

    [Fact]
    public async Task A_name_the_dashboard_does_not_declare_is_ignored_and_never_echoed_and_another_tiles_parameter_is_not_read()
    {
        var s = await SceneAsync();

        var cacheBuster = await FetchAsync(s, "since", "?start=2026-03-10&_=1700000000&token=abc123secret");
        var hostile = await FetchAsync(s, "since", "?start=2026-03-10&x=%27%3B");
        var other = await FetchAsync(s, "until", "?end=2026-03-31&start=not-a-day");

        cacheBuster.Status.Should().Be(HttpStatusCode.OK, cacheBuster.Text);
        cacheBuster.Text.Should().NotContain("abc123secret");
        Total(cacheBuster.Json).Should().Be(6m);
        hostile.Status.Should().Be(HttpStatusCode.OK, hostile.Text);
        other.Status.Should().Be(HttpStatusCode.OK, "this tile binds no start, so a bad start is not its problem");
        Total(other.Json).Should().Be(3m);
    }

    [Fact]
    public async Task A_start_bound_on_a_relative_range_leaves_its_end_open_and_an_end_leaves_its_start_open()
    {
        var shop = await _tiles.ShopAsync();
        var now = DateTime.UtcNow;
        await _tiles.EntriesAsync(shop, Row("a", 5, "n", now), Row("a", 100, "n", now.AddDays(-60)));
        var viewer = await _tiles.ViewerAsync(shop);
        var month = await _tiles.QueryAsync(shop, Measures(), range: new QueryRange { Field = "Day", Relative = "thisMonth" });
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name],
            [Number("plain", month), Number("since", month, "total", "start"), Number("until", month, "total", bindTo: "end")], [Day("start"), Day("end")]);
        string Days(int ago) => now.AddDays(-ago).ToString("yyyy-MM-dd");

        var window = await TileKit.FetchAsync(viewer.Client, Url(slug, "plain"));
        var since = await TileKit.FetchAsync(viewer.Client, Url(slug, "since", $"?start={Days(80)}"));
        var until = await TileKit.FetchAsync(viewer.Client, Url(slug, "until", $"?end={Days(30)}"));

        Total(window.Json).Should().Be(5m, "the saved range is this month, which holds only today's entry");
        Total(since.Json).Should().Be(105m, "a start 80 days back and no end reaches both entries");
        Total(until.Json).Should().Be(100m, "an end 30 days back and no start reaches only the old entry");
    }

    [Fact]
    public async Task A_day_that_clashes_with_the_saved_range_is_a_400_naming_the_parameter_and_giving_no_day()
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 1, "n", At(2026, 2, 1)), Row("a", 2, "n", At(2026, 3, 15)));
        var viewer = await _tiles.ViewerAsync(shop);
        var saved = await _tiles.QueryAsync(shop, Measures(), range: new QueryRange { Field = "Day", From = "2026-01-01", To = "2026-03-31" });
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name],
            [Number("since", saved, "total", "start"), Number("until", saved, "total", bindTo: "end")], [Day("start"), Day("end")]);

        var late = await TileKit.FetchAsync(viewer.Client, Url(slug, "since", "?start=2026-06-01"));
        var early = await TileKit.FetchAsync(viewer.Client, Url(slug, "until", "?end=2025-12-01"));
        var inside = await TileKit.FetchAsync(viewer.Client, Url(slug, "since", "?start=2026-03-10"));

        inside.Status.Should().Be(HttpStatusCode.OK, "the control: a day inside the saved range runs");
        Total(inside.Json).Should().Be(2m);
        late.Status.Should().Be(HttpStatusCode.BadRequest, late.Text);
        late.Text.Should().Contain("'start'").And.NotContain("2026-03-31").And.NotContain("2026-06-01");
        early.Status.Should().Be(HttpStatusCode.BadRequest, early.Text);
        early.Text.Should().Contain("'end'").And.NotContain("2026-01-01").And.NotContain("2025-12-01");
    }
}
