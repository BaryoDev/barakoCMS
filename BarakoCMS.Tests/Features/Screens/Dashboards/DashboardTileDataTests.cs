using System.Net;
using FluentAssertions;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>The figures a tile's data route answers, and that they are the caller's own, read at the fetch (#1202).</summary>
[Collection("Integration1")]
public class DashboardTileDataTests(IntegrationTestFixture fixture)
{
    private readonly TileKit _tiles = new(fixture);

    [Fact]
    public async Task A_tile_returns_the_rows_and_totals_the_run_route_returns_for_the_same_caller()
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 10), Row("a", 20), Row("b", 5), Row("c", 100));
        var viewer = await _tiles.ViewerAsync(shop, null, SystemCapabilities.ManageQueries);
        var totals = await _tiles.QueryAsync(shop, Measures());
        var byTitle = await _tiles.QueryAsync(shop, Measures(), groupBy: "Title");
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name], [Number("paid", totals), Chart("by-title", byTitle, "total"), Table("top", byTitle)]);

        var number = await FetchAsync(viewer.Client, Url(slug, "paid"));
        var chart = await FetchAsync(viewer.Client, Url(slug, "by-title"));
        var table = await FetchAsync(viewer.Client, Url(slug, "top"));
        var runTotals = await RunAsync(viewer.Client, totals);
        var runGroups = await RunAsync(viewer.Client, byTitle);

        number.Status.Should().Be(HttpStatusCode.OK, number.Text);
        chart.Status.Should().Be(HttpStatusCode.OK, chart.Text);
        table.Status.Should().Be(HttpStatusCode.OK, table.Text);
        Total(number.Json).Should().Be(135m, "10 + 20 + 5 + 100");
        number.Json.GetProperty("totals").GetProperty("n").GetDecimal().Should().Be(4m);
        number.Json.GetProperty("rows").GetRawText().Should().Be(runTotals.GetProperty("rows").GetRawText());
        number.Json.GetProperty("totals").GetRawText().Should().Be(runTotals.GetProperty("totals").GetRawText());

        foreach (var grouped in new[] { chart, table })
        {
            grouped.Json.GetProperty("rows").GetArrayLength().Should().Be(3, "three titles, so a wrong grouping would not give three rows");
            grouped.Json.GetProperty("rows").GetRawText().Should().Be(runGroups.GetProperty("rows").GetRawText());
            grouped.Json.GetProperty("totals").GetRawText().Should().Be(runGroups.GetProperty("totals").GetRawText());
            grouped.Json.GetProperty("count").GetInt32().Should().Be(3);
            grouped.Json.GetProperty("truncated").GetBoolean().Should().BeFalse();
            grouped.Json.GetProperty("groups").EnumerateArray().Select(g => g.GetString()).Should().Equal("Title");
            grouped.Json.GetProperty("measures").EnumerateArray().Select(g => g.GetString()).Should().Equal("n", "total");
        }

        number.Json.GetProperty("groups").GetArrayLength().Should().Be(0);
        number.Json.GetProperty("tile").GetString().Should().Be("paid");
        number.Json.GetProperty("kind").GetString().Should().Be("number");
        chart.Json.GetProperty("kind").GetString().Should().Be("chart");
        table.Json.GetProperty("kind").GetString().Should().Be("table");
    }

    [Fact]
    public async Task Two_callers_get_the_figures_their_own_row_rules_give()
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 10, "north"), Row("a", 20, "south"), Row("b", 5, "north"));
        var north = await _tiles.ViewerAsync(shop, "north");
        var everyone = await _tiles.ViewerAsync(shop, null, SystemCapabilities.ManageQueries);
        var totals = await _tiles.QueryAsync(shop, Measures());
        var byTitle = await _tiles.QueryAsync(shop, Measures(), groupBy: "Title");
        var slug = await _tiles.SaveAsync(shop, [north.Role.Name, everyone.Role.Name], [Number("paid", totals), Table("top", byTitle)]);

        var narrow = await FetchAsync(north.Client, Url(slug, "paid"));
        var wide = await FetchAsync(everyone.Client, Url(slug, "paid"));
        var narrowRows = await FetchAsync(north.Client, Url(slug, "top"));
        var adminRun = await RunAsync(everyone.Client, totals);

        narrow.Status.Should().Be(HttpStatusCode.OK, narrow.Text);
        Total(narrow.Json).Should().Be(15m, "the south entry is hidden from this caller, so 35 would mean the dashboard's roles were used");
        Total(wide.Json).Should().Be(35m);
        Total(adminRun).Should().Be(35m, "the run route of a person who reads everything differs from the north caller's tile");
        narrowRows.Json.GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("Title").GetString() == "a").GetProperty("total").GetDecimal().Should().Be(10m);
    }

    [Fact]
    public async Task A_caller_with_two_roles_gets_the_union_of_their_rules()
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 10, "north"), Row("a", 20, "south"), Row("b", 5, "east"));
        var north = await _tiles.ViewerAsync(shop, "north");
        var south = await _tiles.ViewerAsync(shop, "south");
        var both = await _tiles.MemberOfAsync(shop, north.Role, south.Role);
        var totals = await _tiles.QueryAsync(shop, Measures());
        var slug = await _tiles.SaveAsync(shop, [north.Role.Name, south.Role.Name], [Number("paid", totals)]);

        var onlyNorth = await FetchAsync(north.Client, Url(slug, "paid"));
        var onlySouth = await FetchAsync(south.Client, Url(slug, "paid"));
        var union = await FetchAsync(both, Url(slug, "paid"));

        Total(onlyNorth.Json).Should().Be(10m);
        Total(onlySouth.Json).Should().Be(20m);
        Total(union.Json).Should().Be(30m, "the two roles' rows together, and not the east row either role hides");
    }

    [Fact]
    public async Task A_tile_reads_only_its_own_tenant_when_two_tenants_use_one_slug()
    {
        var first = await _tiles.ShopAsync();
        var second = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(first, Row("a", 10));
        await _tiles.EntriesAsync(second, Row("a", 1000));
        var firstViewer = await _tiles.ViewerAsync(first);
        var secondViewer = await _tiles.ViewerAsync(second);
        var query = TestNames.Slug("shared");
        var dashboard = NewSlug();
        foreach (var (shop, viewer) in new[] { (first, firstViewer), (second, secondViewer) })
        {
            await _tiles.QueryAsync(shop, Measures(), slug: query);
            await _tiles.SaveAsync(shop, [viewer.Role.Name], [Number("paid", query)], slug: dashboard);
        }

        var theirs = await FetchAsync(firstViewer.Client, Url(dashboard, "paid"));
        var others = await FetchAsync(secondViewer.Client, Url(dashboard, "paid"));

        Total(theirs.Json).Should().Be(10m, "1000 is the other tenant's entry");
        Total(others.Json).Should().Be(1000m);
    }

    [Fact]
    public async Task A_changed_query_is_read_at_the_next_fetch()
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 10, "north"), Row("a", 20, "south"));
        var viewer = await _tiles.ViewerAsync(shop);
        var query = await _tiles.QueryAsync(shop, Measures());
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name], [Number("paid", query)]);
        Total((await FetchAsync(viewer.Client, Url(slug, "paid"))).Json).Should().Be(30m, "the control, before the query changes");

        await _tiles.ChangeQueryAsync(shop.Tenant, query, q => q.Filters = [new QueryFilter { Field = "Notes", Op = "eq", Value = "north" }]);
        var narrowed = await FetchAsync(viewer.Client, Url(slug, "paid"));
        await _tiles.ChangeQueryAsync(shop.Tenant, query, q => q.Measures = [new QueryMeasure { Fn = "count", As = "n" }]);
        var lost = await FetchAsync(viewer.Client, Url(slug, "paid"));

        narrowed.Status.Should().Be(HttpStatusCode.OK, narrowed.Text);
        Total(narrowed.Json).Should().Be(10m, "the new filter is read at the next fetch, with no cache");
        lost.Status.Should().Be(HttpStatusCode.Forbidden, "the measure the tile reads is gone");
    }

    [Fact]
    public async Task A_deleted_query_makes_a_tile_unavailable_and_a_restore_heals_it()
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 10));
        var viewer = await _tiles.ViewerAsync(shop);
        var query = await _tiles.QueryAsync(shop, Measures());
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name], [Number("paid", query)]);
        (await FetchAsync(viewer.Client, Url(slug, "paid"))).Status.Should().Be(HttpStatusCode.OK, "the control");

        await _tiles.ChangeQueryAsync(shop.Tenant, query, q => q.DeletedAt = DateTime.UtcNow);
        var deleted = await FetchAsync(viewer.Client, Url(slug, "paid"));
        await _tiles.Kit.RestoreAsync(shop.Tenant, query);
        var restored = await FetchAsync(viewer.Client, Url(slug, "paid"));

        deleted.Status.Should().Be(HttpStatusCode.Forbidden);
        restored.Status.Should().Be(HttpStatusCode.OK, restored.Text);
        Total(restored.Json).Should().Be(10m);
    }

    [Fact]
    public async Task A_tile_answer_is_never_stored_by_a_cache()
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 10));
        var viewer = await _tiles.ViewerAsync(shop);
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name], [Number("paid", await _tiles.QueryAsync(shop, Measures()))]);

        var answered = await FetchAsync(viewer.Client, Url(slug, "paid"));
        var missing = await FetchAsync(viewer.Client, Url(slug, "nope"));

        answered.Status.Should().Be(HttpStatusCode.OK, answered.Text);
        answered.Response.Headers.CacheControl.Should().NotBeNull("the header is sent, and a missing one must not read as fine");
        answered.Response.Headers.CacheControl!.NoStore.Should().BeTrue("the figures differ by caller");
        missing.Response.Headers.CacheControl.Should().NotBeNull();
        missing.Response.Headers.CacheControl!.NoStore.Should().BeTrue("a refusal is as caller bound as an answer");
    }
}
