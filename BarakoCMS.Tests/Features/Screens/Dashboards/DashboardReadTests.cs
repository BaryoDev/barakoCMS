using System.Net;
using System.Text.Json;
using FluentAssertions;
using Marten;
using barakoCMS.Features.Screens;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.ScreenKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>What a read returns for a stored dashboard, to whom, and what the manager's view says about a tile that cannot run (#1202).</summary>
[Collection("Integration1")]
public class DashboardReadTests(IntegrationTestFixture fixture)
{
    private readonly DashboardKit _kit = new(fixture);

    private static JsonElement Find(JsonElement page, string slug) =>
        page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("slug").GetString() == slug);

    [Fact]
    public async Task A_role_never_receives_a_dashboard_it_is_not_listed_on()
    {
        var w = await _kit.WorldAsync();
        var other = await _kit.Screens.RoleAsync(w.Tenant, [Reads(w.Type.Name)]);
        var listed = await _kit.Screens.ClientAsync(w.Tenant, w.Clerk);
        var unlisted = await _kit.Screens.ClientAsync(w.Tenant, other);
        var slug = NewSlug();
        (await TrySaveAsync(w.Manager, Dashboard(slug, [w.Clerk.Name], [Number("visible-tile", w.Totals)]))).Status.Should().Be(HttpStatusCode.OK);

        var seen = await JsonAsync(listed, "/api/screens");
        var hidden = await unlisted.GetAsync("/api/screens", Ct);
        var hiddenText = await hidden.Content.ReadAsStringAsync(Ct);
        var get = await unlisted.GetAsync($"/api/screens/{slug}", Ct);
        var missing = await unlisted.GetAsync($"/api/screens/{NewSlug()}", Ct);

        Slugs(seen).Should().Equal(slug);
        Find(seen, slug).GetProperty("tiles").GetArrayLength().Should().Be(1);
        Find(seen, slug).TryGetProperty("roles", out _).Should().BeFalse("role names are the manager's");
        hiddenText.Should().NotContain(slug).And.NotContain("visible-tile");
        get.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await get.Content.ReadAsStringAsync(Ct)).Should().Be(await missing.Content.ReadAsStringAsync(Ct), "a hidden dashboard answers as a slug that is not there");
    }

    [Fact]
    public async Task A_tile_in_a_caller_answer_names_no_query_no_content_type_and_no_filter_field()
    {
        var w = await _kit.WorldAsync();
        var filtered = await _kit.QueryAsync(w.Tenant, w.Type.Name, Measures(), groupBy: "Title",
            filters: [new QueryFilter { Field = "Notes", Op = "eq", Value = "x" }]);
        var slug = NewSlug();
        (await TrySaveAsync(w.Manager, Dashboard(slug, [w.Clerk.Name], [Chart("by-title", filtered), Number("paid", w.Totals)]))).Status.Should().Be(HttpStatusCode.OK);
        var clerk = await _kit.Screens.ClientAsync(w.Tenant, w.Clerk);

        var response = await clerk.GetAsync($"/api/screens/{slug}", Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        var screen = await BodyAsync(response);
        var asManager = Find(await JsonAsync(w.Manager, "/api/screens?all=true"), slug);

        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        screen.GetProperty("tiles").GetArrayLength().Should().Be(2);
        screen.GetProperty("kind").GetString().Should().Be("dashboard");
        screen.GetProperty("contentType").ValueKind.Should().Be(JsonValueKind.Null);
        screen.GetProperty("fields").GetArrayLength().Should().Be(0);
        screen.GetProperty("actions").GetArrayLength().Should().Be(0);
        foreach (var tile in screen.GetProperty("tiles").EnumerateArray())
        {
            tile.TryGetProperty("query", out _).Should().BeFalse("the query slug is the manager's view");
            tile.TryGetProperty("problem", out _).Should().BeFalse("the problem is the manager's view");
        }
        foreach (var secret in new[] { filtered, w.Totals, w.Type.Name, "Notes", "Amount" })
        {
            text.Should().NotContain(secret);
        }

        asManager.GetProperty("tiles").EnumerateArray().Select(t => t.GetProperty("query").GetString()).Should().Equal(filtered, w.Totals);
        asManager.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).Should().Equal(w.Clerk.Name);
    }

    [Fact]
    public async Task The_manager_view_says_why_a_tile_cannot_run_and_a_restore_clears_it()
    {
        var w = await _kit.WorldAsync();
        var rows = await _kit.QueryAsync(w.Tenant, w.Type.Name, null);
        var deleted = await _kit.QueryAsync(w.Tenant, w.Type.Name, Measures(), deleted: true);
        var otherTenant = await _kit.Screens.TenantAsync();
        var theirs = await _kit.QueryAsync(otherTenant, (await _kit.Screens.TypeAsync(otherTenant)).Name, Measures());
        var slug = NewSlug();
        await _kit.StoreAsync(w.Tenant, slug, [w.Clerk.Id],
            NumberTile("fine", w.Totals), NumberTile("rows", rows), NumberTile("deleted", deleted), NumberTile("missing", "no-such-query"),
            NumberTile("alias", w.Totals, "gone"), NumberTile("grouping", w.ByTitle), NumberTile("range", w.Totals, bindFrom: "start"), NumberTile("rangeEnd", w.Totals, bindTo: "end"), NumberTile("elsewhere", theirs));

        string? Problem(JsonElement screen, string tile) => screen.GetProperty("tiles").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == tile).TryGetProperty("problem", out var p) ? p.GetString() : null;

        var before = Find(await JsonAsync(w.Manager, "/api/screens?all=true"), slug);
        await _kit.RestoreAsync(w.Tenant, deleted);
        var after = Find(await JsonAsync(w.Manager, "/api/screens?all=true"), slug);

        before.GetProperty("tiles").GetArrayLength().Should().Be(9);
        Problem(before, "fine").Should().BeNull();
        Problem(before, "rows").Should().Contain("returns rows");
        Problem(before, "deleted").Should().Contain("is deleted");
        Problem(before, "missing").Should().Contain("does not exist");
        Problem(before, "alias").Should().Contain("no measure 'gone'");
        Problem(before, "grouping").Should().Contain("no group by");
        Problem(before, "range").Should().Contain("no range");
        Problem(before, "rangeEnd").Should().Contain("no range");
        Problem(before, "elsewhere").Should().Contain("does not exist", "a query of another tenant is not this tenant's query");
        Problem(after, "deleted").Should().BeNull("a restored query heals the tile");
    }

    [Fact]
    public async Task A_dashboard_answers_with_its_parameters_in_the_module_parameter_shape()
    {
        var w = await _kit.WorldAsync();
        var slug = NewSlug();
        var saved = await TrySaveAsync(w.Manager, Dashboard(slug, [w.Clerk.Name],
            [Number("paid", w.Ranged, bindFrom: "start", bindTo: "end")], [Day("start"), Day("end", "2026-12-31")]));
        var clerk = await _kit.Screens.ClientAsync(w.Tenant, w.Clerk);

        var screen = await JsonAsync(clerk, $"/api/screens/{slug}");
        var parameters = screen.GetProperty("parameters").EnumerateArray().ToList();

        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        parameters.Select(p => p.GetProperty("name").GetString()).Should().Equal("start", "end");
        parameters.Should().OnlyContain(p => p.GetProperty("type").GetString() == "date" && p.GetProperty("choices").GetArrayLength() == 0);
        parameters[1].GetProperty("default").GetString().Should().Be("2026-12-31");
        parameters[1].GetProperty("required").GetBoolean().Should().BeFalse();
        var tile = screen.GetProperty("tiles")[0];
        tile.GetProperty("from").GetString().Should().Be("start");
        tile.GetProperty("to").GetString().Should().Be("end");
    }

    [Fact]
    public async Task A_unit_a_series_unit_and_a_required_parameter_are_stored_and_answered_as_saved()
    {
        var w = await _kit.WorldAsync();
        var slug = NewSlug();
        var saved = await TrySaveAsync(w.Manager, Dashboard(slug, [w.Clerk.Name],
            [Number("paid", w.Totals, "n", unit: "PHP"), Chart("by-title", w.ByTitle, "n", seriesUnit: "PHP")],
            [Day("start", required: true), Day("end")]));
        var clerk = await _kit.Screens.ClientAsync(w.Tenant, w.Clerk);

        var screen = await JsonAsync(clerk, $"/api/screens/{slug}");
        var stored = (await _kit.Screens.ReadAsync(w.Tenant, s => s.Query<ScreenDefinition>().SingleAsync(d => d.Slug == slug, Ct)))!;

        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        var tiles = screen.GetProperty("tiles").EnumerateArray().ToList();
        tiles[0].GetProperty("unit").GetString().Should().Be("PHP", "the unit is stored and answered");
        tiles[1].GetProperty("series")[0].GetProperty("unit").GetString().Should().Be("PHP");
        tiles[1].GetProperty("series")[0].GetProperty("label").GetString().Should().Be("n");
        var parameters = screen.GetProperty("parameters").EnumerateArray().ToList();
        parameters[0].GetProperty("required").GetBoolean().Should().BeTrue();
        parameters[1].GetProperty("required").GetBoolean().Should().BeFalse("the control: the other parameter is not required");
        stored.Tiles!.Should().HaveCount(2);
        stored.Tiles[0].Unit.Should().Be("PHP");
        stored.Tiles[1].Series[0].Unit.Should().Be("PHP");
        stored.Parameters!.Select(p => p.Required).Should().Equal(true, false);
    }

    [Fact]
    public async Task A_list_answer_has_no_tiles_property_and_a_dashboard_next_to_it_does_not_change_it()
    {
        var w = await _kit.WorldAsync();
        var listSlug = NewSlug();
        (await ScreenKit.SaveAsync(w.Manager, Screen(listSlug, w.Type.Name, ["Title"], [w.Clerk.Name]))).StatusCode.Should().Be(HttpStatusCode.OK);
        var alone = Find(await JsonAsync(w.Manager, "/api/screens?all=true"), listSlug).GetRawText();
        (await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals)]))).Status.Should().Be(HttpStatusCode.OK);

        var beside = Find(await JsonAsync(w.Manager, "/api/screens?all=true"), listSlug);

        beside.TryGetProperty("tiles", out _).Should().BeFalse();
        beside.GetProperty("parameters").GetArrayLength().Should().Be(0);
        beside.GetRawText().Should().Be(alone.Replace("\"order\":0", $"\"order\":{beside.GetProperty("order").GetInt32()}"));
    }

    [Fact]
    public async Task The_openapi_document_shows_tiles_and_parameters_of_a_save_as_arrays_of_their_objects()
    {
        using var document = await BarakoCMS.Tests.OpenApiTagTests.FetchDocumentAsync(fixture);
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var body = schemas.GetProperty("BarakoCMSFeaturesScreensScreenBody").GetProperty("properties");

        foreach (var (member, item) in new[] { ("tiles", "BarakoCMSFeaturesScreensScreenTileBody"), ("parameters", "BarakoCMSFeaturesScreensScreenParameterBody") })
        {
            var property = body.GetProperty(member);
            property.GetProperty("type").GetString().Should().Be("array", $"the converter reads '{member}' leniently, and the document still says what to send");
            property.GetProperty("items").GetRawText().Should().Contain($"#/components/schemas/{item}");
            schemas.GetProperty(item).GetProperty("properties").EnumerateObject().Should().NotBeEmpty();
        }
    }
}
