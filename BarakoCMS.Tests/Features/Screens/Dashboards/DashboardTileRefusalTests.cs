using System.Net;
using FluentAssertions;
using barakoCMS.Features.Screens.Tile;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>What a tile answers when its query is gone, changed or not readable, when the work is too big, and how many rows it gives (#1202).</summary>
[Collection("Integration1")]
public class DashboardTileRefusalTests(IntegrationTestFixture fixture)
{
    private readonly TileKit _tiles = new(fixture);

    private sealed record Scene(Shop Shop, Viewer Viewer, string Dashboard, string Query, string Path);

    private async Task<Scene> SceneAsync(bool bound = false)
    {
        var shop = await _tiles.ShopAsync();
        await _tiles.EntriesAsync(shop, Row("a", 10), Row("b", 20));
        var viewer = await _tiles.ViewerAsync(shop);
        var query = await _tiles.QueryAsync(shop, Measures(), range: new QueryRange { Field = "Day" });
        var tile = Number("paid", query, "total", bound ? "start" : null);
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name], [tile], bound ? [Day("start")] : null);
        var path = Url(slug, "paid", bound ? "?start=2020-01-01" : string.Empty);
        (await FetchAsync(viewer.Client, path)).Status.Should().Be(HttpStatusCode.OK, "the control: the tile runs before anything is broken");
        return new Scene(shop, viewer, slug, query, path);
    }

    /// <summary>Each cause the saved query or the caller's rules can give a tile after the save, and what breaks it.</summary>
    private Dictionary<string, (bool Bound, Func<Scene, Task> Break)> Causes() => new()
    {
        ["a field the caller may not read"] = (false, s => _tiles.ChangeTypeAsync(s.Shop.Tenant, s.Shop.Type.Id,
            t => t.Fields.Single(f => f.Name == "Amount").Sensitivity = SensitivityLevel.Sensitive)),
        ["a deleted query"] = (false, s => _tiles.ChangeQueryAsync(s.Shop.Tenant, s.Query, q => q.DeletedAt = DateTime.UtcNow)),
        ["an erased query"] = (false, s => _tiles.DeleteQueryAsync(s.Shop.Tenant, s.Query)),
        ["a measure that is gone"] = (false, s => _tiles.ChangeQueryAsync(s.Shop.Tenant, s.Query, q => q.Measures = [new QueryMeasure { Fn = "count", As = "n" }])),
        ["a grouping the number tile cannot read"] = (false, s => _tiles.ChangeQueryAsync(s.Shop.Tenant, s.Query, q => q.GroupBy = [new QueryGroup { Field = "Title" }])),
        ["a query that now returns rows"] = (false, s => _tiles.ChangeQueryAsync(s.Shop.Tenant, s.Query, q =>
        {
            q.Measures = null;
            q.GroupBy = null;
            q.Range = null;
            q.Fields = ["Title"];
        })),
        ["a range that is gone"] = (true, s => _tiles.ChangeQueryAsync(s.Shop.Tenant, s.Query, q => q.Range = null)),
        ["a content type that is gone"] = (false, s => _tiles.DeleteTypeAsync(s.Shop.Tenant, s.Shop.Type.Id)),
        ["a role with no Read rule on the type"] = (false, s => _tiles.ChangeRoleAsync(s.Shop.Tenant, s.Viewer.Role.Id, r => r.Permissions = [ScreenKit.Reads("some-other-type")])),
    };

    [Fact]
    public async Task A_refusal_from_the_query_or_the_callers_rules_answers_403_with_one_sentence_and_no_name()
    {
        string? first = null;
        foreach (var (cause, (bound, breakIt)) in Causes())
        {
            var scene = await SceneAsync(bound);
            await breakIt(scene);

            var answer = await FetchAsync(scene.Viewer.Client, scene.Path);

            answer.Status.Should().Be(HttpStatusCode.Forbidden, cause);
            answer.Text.Should().Contain(TileMessages.Unavailable, cause);
            first ??= answer.Meaning;
            answer.Meaning.Should().Be(first, $"{cause} answers the body every other cause does");
            foreach (var name in new[] { scene.Query, scene.Shop.Type.Name, "Amount", "Title", "Notes", "Secret", "Day", "total", "some-other-type" })
            {
                answer.Text.Should().NotContain(name, $"{cause} must not name the query, the type or a field");
            }
        }

        first.Should().NotBeNull("the causes were walked");
        first.Should().Contain(TileMessages.Unavailable);
    }

    [Fact]
    public async Task A_tile_that_binds_a_parameter_its_dashboard_does_not_declare_answers_the_fixed_sentence()
    {
        var shop = await _tiles.ShopAsync();
        var viewer = await _tiles.ViewerAsync(shop);
        var query = await _tiles.QueryAsync(shop, Measures(), range: new QueryRange { Field = "Day" });
        var slug = DashboardKit.NewSlug();
        await _tiles.Kit.StoreAsync(shop.Tenant, slug, [viewer.Role.Id], NumberTile("paid", query, "total", bindFrom: "start"));

        var answer = await FetchAsync(viewer.Client, Url(slug, "paid", "?start=2026-01-01"));

        answer.Status.Should().Be(HttpStatusCode.Forbidden);
        answer.Text.Should().Contain(TileMessages.Unavailable);
    }

    [Fact]
    public async Task A_capacity_refusal_is_answered_400_with_its_cap()
    {
        var shop = await _tiles.ShopAsync();
        var viewer = await _tiles.ViewerAsync(shop);
        await _tiles.EntriesAsync(shop, [.. Enumerable.Range(0, 1001).Select(i => Row($"t{i:0000}", 1))]);
        var query = await _tiles.QueryAsync(shop, Measures(), groupBy: "Title");
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name], [Table("top", query)]);

        var answer = await FetchAsync(viewer.Client, Url(slug, "top"));

        answer.Status.Should().Be(HttpStatusCode.BadRequest, answer.Text);
        answer.Text.Should().Contain("1000").And.Contain("Narrow it");
        answer.Text.Should().NotContain(query).And.NotContain("Title");
    }

    /// <summary>
    /// A stored amount of 1e30 sums to a numeric the .NET decimal cannot hold, so reading it throws an
    /// <see cref="OverflowException"/> inside the run. Only the run's catch turns that into a refusal about the size of the
    /// work, and only the tile's own text adds what to do, since the run route's text does not say it.
    /// </summary>
    [Fact]
    public async Task A_total_too_large_to_report_is_answered_400_with_the_text_that_says_to_narrow_it()
    {
        var shop = await _tiles.ShopAsync();
        var viewer = await _tiles.ViewerAsync(shop);
        await _tiles.EntriesAsync(shop, Row("a", 10));
        var query = await _tiles.QueryAsync(shop, Measures());
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name], [Number("paid", query)]);
        var control = await FetchAsync(viewer.Client, Url(slug, "paid"));
        await _tiles.Screens.StoreAsync(shop.Tenant, new Content
        {
            Id = Guid.NewGuid(), ContentType = shop.Type.Name, Status = ContentStatus.Published,
            Data = new Dictionary<string, object> { ["Title"] = "huge", ["Notes"] = "n", ["Amount"] = 1e30, ["Secret"] = "s", ["Day"] = DateTime.UtcNow.ToString("O") },
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });

        var answer = await FetchAsync(viewer.Client, Url(slug, "paid"));

        control.Status.Should().Be(HttpStatusCode.OK, "the control: the same tile runs before the huge amount is stored: " + control.Text);
        Total(control.Json).Should().Be(10m);
        answer.Status.Should().Be(HttpStatusCode.BadRequest, answer.Text);
        var errors = answer.Json.GetProperty("errors").EnumerateArray().ToList();
        errors.Should().HaveCount(1, answer.Text);
        errors[0].GetProperty("reason").GetString().Should().Be("A total is too large to report. Narrow it with a filter or a date range.");
        answer.Text.Should().NotContain(query).And.NotContain("Amount").And.NotContain("1E+30");
    }

    [Fact]
    public async Task A_table_tile_returns_100_rows_with_the_real_count_and_truncated_and_a_chart_over_100_groups_is_refused_with_100_in_the_message()
    {
        var shop = await _tiles.ShopAsync();
        var viewer = await _tiles.ViewerAsync(shop);
        await _tiles.EntriesAsync(shop, [.. Enumerable.Range(0, 101).Select(i => Row($"t{i:000}", 1, i < 100 ? "x" : "y"))]);
        var every = await _tiles.QueryAsync(shop, Measures(), groupBy: "Title");
        var hundred = await _tiles.QueryAsync(shop, Measures(), groupBy: "Title", filters: [new QueryFilter { Field = "Notes", Op = "eq", Value = "x" }]);
        var slug = await _tiles.SaveAsync(shop, [viewer.Role.Name],
            [Table("all", every), Chart("all-chart", every, "total"), Table("exact", hundred), Chart("exact-chart", hundred, "total")]);

        var cut = await FetchAsync(viewer.Client, Url(slug, "all"));
        var tooMany = await FetchAsync(viewer.Client, Url(slug, "all-chart"));
        var exact = await FetchAsync(viewer.Client, Url(slug, "exact"));
        var exactChart = await FetchAsync(viewer.Client, Url(slug, "exact-chart"));

        cut.Status.Should().Be(HttpStatusCode.OK, cut.Text);
        cut.Json.GetProperty("rows").GetArrayLength().Should().Be(100);
        cut.Json.GetProperty("count").GetInt32().Should().Be(101, "the real number of groups");
        cut.Json.GetProperty("truncated").GetBoolean().Should().BeTrue();
        cut.Json.GetProperty("totals").GetProperty("n").GetDecimal().Should().Be(101m, "the totals cover every group, the cut one included");
        cut.Json.GetProperty("rows")[0].GetProperty("Title").GetString().Should().Be("t000", "the first rows in the query's own order");
        tooMany.Status.Should().Be(HttpStatusCode.BadRequest, tooMany.Text);
        tooMany.Text.Should().Contain(TileMessages.TooManyGroups).And.Contain("100");
        exact.Json.GetProperty("rows").GetArrayLength().Should().Be(100);
        exact.Json.GetProperty("truncated").GetBoolean().Should().BeFalse("exactly 100 groups is not cut");
        exactChart.Status.Should().Be(HttpStatusCode.OK, "exactly 100 groups is drawn");
    }

    /// <summary>
    /// The dashboard is stored as it is, not saved, since a save now refuses a role that cannot read the referenced type. A
    /// dashboard stored before that is still answered by the route, with the fixed 403.
    /// </summary>
    [Fact]
    public async Task A_measure_that_follows_a_reference_into_a_type_the_caller_has_no_read_rule_on_is_refused_and_not_zero()
    {
        var tenant = await _tiles.Screens.TenantAsync();
        var line = TestNames.Compact("line");
        var invoice = TestNames.Compact("inv");
        var lineId = Guid.NewGuid();
        await _tiles.Screens.StoreAsync(tenant,
            new ContentTypeDefinition
            {
                Id = Guid.NewGuid(), Name = line, DisplayName = line,
                Fields = [new FieldDefinition { Name = "Amount", Type = "decimal" }],
            },
            new ContentTypeDefinition
            {
                Id = Guid.NewGuid(), Name = invoice, DisplayName = invoice,
                Fields = [new FieldDefinition { Name = "Lines", Type = "reference", ReferenceType = line, Multiple = true }],
            },
            new Content
            {
                Id = lineId, ContentType = line, Status = ContentStatus.Published,
                Data = new Dictionary<string, object> { ["Amount"] = 10m }, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            },
            new Content
            {
                Id = Guid.NewGuid(), ContentType = invoice, Status = ContentStatus.Published,
                Data = new Dictionary<string, object> { ["Lines"] = new List<string> { lineId.ToString() } },
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
        var both = await _tiles.Screens.RoleAsync(tenant, [ScreenKit.Reads(invoice), ScreenKit.Reads(line)]);
        var invoicesOnly = await _tiles.Screens.RoleAsync(tenant, [ScreenKit.Reads(invoice)]);
        var query = await _tiles.Kit.QueryAsync(tenant, invoice,
            [new QueryMeasure { Fn = "sum", Field = "Amount", As = "total", Via = "Lines" }]);
        var slug = DashboardKit.NewSlug();
        await _tiles.Kit.StoreAsync(tenant, slug, [both.Id, invoicesOnly.Id], NumberTile("billed", query));

        var control = await FetchAsync(await _tiles.Screens.ClientAsync(tenant, both), Url(slug, "billed"));
        var refused = await FetchAsync(await _tiles.Screens.ClientAsync(tenant, invoicesOnly), Url(slug, "billed"));

        control.Status.Should().Be(HttpStatusCode.OK, control.Text);
        Total(control.Json).Should().Be(10m, "the control: a caller who reads both types gets the figure");
        refused.Status.Should().Be(HttpStatusCode.Forbidden, "a caller with no rule on the referenced type is refused, not given a zero");
        refused.Text.Should().Contain(TileMessages.Unavailable).And.NotContain(line);
    }
}
