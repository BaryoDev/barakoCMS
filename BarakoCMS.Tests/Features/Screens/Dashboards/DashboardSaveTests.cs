using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Marten;
using barakoCMS.Features.Screens;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.ScreenKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>
/// What a save of a dashboard checks against the saved queries and the roles (#1202). Each refusal has the
/// same save, with the one thing put right, as its control.
/// </summary>
[Collection("Integration1")]
public class DashboardSaveTests(IntegrationTestFixture fixture)
{
    private readonly DashboardKit _kit = new(fixture);

    [Fact]
    public async Task A_number_tile_needs_a_measure_the_query_has_and_a_query_with_no_group()
    {
        var w = await _kit.WorldAsync();

        var good = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals)]));
        var gone = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals, "nope")]));
        var grouped = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.ByTitle)]));

        good.Status.Should().Be(HttpStatusCode.OK, good.Text);
        gone.Status.Should().Be(HttpStatusCode.BadRequest, gone.Text);
        gone.Text.Should().Contain("Tile 'paid'").And.Contain("no measure 'nope'");
        grouped.Status.Should().Be(HttpStatusCode.BadRequest, grouped.Text);
        grouped.Text.Should().Contain("no group by");
    }

    [Fact]
    public async Task A_chart_tile_needs_one_group_series_the_query_has_and_a_table_takes_any_aggregate()
    {
        var w = await _kit.WorldAsync();

        var good = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Chart("by-title", w.ByTitle), Table("all", w.Totals)]));
        var noGroup = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Chart("by-title", w.Totals)]));
        var gone = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Chart("by-title", w.ByTitle, "zzz")]));
        var twoGroups = await _kit.QueryAsync(w.Tenant, w.Type.Name, Measures(), groupBy: "Title", thenBy: "Notes");
        var two = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Chart("by-two", twoGroups)]));

        good.Status.Should().Be(HttpStatusCode.OK, good.Text);
        noGroup.Status.Should().Be(HttpStatusCode.BadRequest, noGroup.Text);
        noGroup.Text.Should().Contain("exactly one group by");
        gone.Status.Should().Be(HttpStatusCode.BadRequest, gone.Text);
        gone.Text.Should().Contain("no measure 'zzz'");
        two.Status.Should().Be(HttpStatusCode.BadRequest, two.Text);
        two.Text.Should().Contain("exactly one group by", "a chart over two groups is as refused as one over none");
    }

    [Fact]
    public async Task A_tile_over_a_query_that_returns_rows_a_deleted_query_or_a_missing_query_is_refused()
    {
        var w = await _kit.WorldAsync();
        var rows = await _kit.QueryAsync(w.Tenant, w.Type.Name, null);
        var deleted = await _kit.QueryAsync(w.Tenant, w.Type.Name, Measures(), deleted: true);
        var ghost = await _kit.QueryAsync(w.Tenant, "ghost-type", Measures());

        var good = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals)]));
        var returnsRows = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Table("rows", rows)]));
        var wasDeleted = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", deleted)]));
        var missing = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", "no-such-query")]));
        var noType = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", ghost)]));

        good.Status.Should().Be(HttpStatusCode.OK, good.Text);
        returnsRows.Status.Should().Be(HttpStatusCode.BadRequest, returnsRows.Text);
        returnsRows.Text.Should().Contain("returns rows");
        wasDeleted.Status.Should().Be(HttpStatusCode.BadRequest, wasDeleted.Text);
        wasDeleted.Text.Should().Contain($"no saved query '{deleted}'");
        missing.Status.Should().Be(HttpStatusCode.BadRequest, missing.Text);
        missing.Text.Should().Contain("no saved query 'no-such-query'");
        noType.Status.Should().Be(HttpStatusCode.BadRequest, noType.Text);
        noType.Text.Should().Contain("the saved query cannot run").And.Contain("'ghost-type' does not exist");
        noType.Text.Should().NotContain("the role '", "the type is gone for every role, so no role is blamed");
    }

    [Fact]
    public async Task A_tile_that_binds_a_parameter_needs_a_query_with_a_range_and_a_declared_parameter()
    {
        var w = await _kit.WorldAsync();
        object[] days = [Day("start"), Day("end", "2026-12-31")];

        var good = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Ranged, bindFrom: "start", bindTo: "end")], days));
        var noRange = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals, bindFrom: "start")], days));
        var undeclared = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Ranged, bindFrom: "begin")], days));
        var onlyTo = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals, bindTo: "end")], days));
        var onlyToControl = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Ranged, bindTo: "end")], days));

        good.Status.Should().Be(HttpStatusCode.OK, good.Text);
        noRange.Status.Should().Be(HttpStatusCode.BadRequest, noRange.Text);
        noRange.Text.Should().Contain("has no range");
        undeclared.Status.Should().Be(HttpStatusCode.BadRequest, undeclared.Text);
        undeclared.Text.Should().Contain("names no parameter");
        onlyTo.Status.Should().Be(HttpStatusCode.BadRequest, "a bound end alone has no range to move either: " + onlyTo.Text);
        onlyTo.Text.Should().Contain("has no range");
        onlyToControl.Status.Should().Be(HttpStatusCode.OK, onlyToControl.Text);
    }

    [Fact]
    public async Task A_query_of_another_tenant_with_the_same_slug_is_not_found_by_a_tile()
    {
        var w = await _kit.WorldAsync();
        var elsewhere = await _kit.Screens.TenantAsync();
        var theirType = await _kit.Screens.TypeAsync(elsewhere);
        var theirs = await _kit.QueryAsync(elsewhere, theirType.Name, Measures(), slug: "shared-slug-query");

        var refused = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", theirs)]));
        await _kit.QueryAsync(w.Tenant, w.Type.Name, Measures(), slug: "shared-slug-query");
        var control = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", theirs)]));

        refused.Status.Should().Be(HttpStatusCode.BadRequest, refused.Text);
        refused.Text.Should().Contain("no saved query 'shared-slug-query' exists in this tenant");
        control.Status.Should().Be(HttpStatusCode.OK, "the same slug saved in this tenant is found: " + control.Text);
    }

    [Fact]
    public async Task Every_listed_role_must_run_every_tile_and_the_refusal_names_the_role_and_the_tile()
    {
        var w = await _kit.WorldAsync();
        var trusted = await _kit.Screens.RoleAsync(w.Tenant, [Reads(w.Type.Name)], SystemCapabilities.ViewSensitive);
        var titleOnly = await _kit.Screens.RoleAsync(w.Tenant, [Reads(w.Type.Name, "Title")]);
        var noRule = await _kit.Screens.RoleAsync(w.Tenant);
        var bySecret = await _kit.QueryAsync(w.Tenant, w.Type.Name, [new QueryMeasure { Fn = "count", As = "n" }], groupBy: "Secret");
        var filtered = await _kit.QueryAsync(w.Tenant, w.Type.Name, [new QueryMeasure { Fn = "count", As = "n" }], groupBy: "Title",
            filters: [new QueryFilter { Field = "Notes", Op = "eq", Value = "x" }]);
        var summed = await _kit.QueryAsync(w.Tenant, w.Type.Name, Measures());
        var dated = await _kit.QueryAsync(w.Tenant, w.Type.Name, [new QueryMeasure { Fn = "count", As = "n" }],
            range: new QueryRange { Field = "Day", Relative = "today" });

        var saved = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name, trusted.Name], [Number("paid", w.Totals)]));
        var control = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [trusted.Name], [Table("secrets", bySecret)]));
        var sensitive = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Table("secrets", bySecret)]));
        var filter = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [titleOnly.Name], [Table("filtered", filtered)]));
        var measure = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [titleOnly.Name], [Number("paid", summed)]));
        var range = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [titleOnly.Name], [Number("today", dated, "n")]));
        var none = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [noRule.Name], [Number("paid", w.Totals)]));
        var filteredControl = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Table("filtered", filtered)]));
        var datedControl = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("today", dated, "n")]));
        var oneOfTwo = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name, titleOnly.Name], [Number("paid", w.Totals)]));

        saved.Status.Should().Be(HttpStatusCode.OK, "two roles that can run the query: " + saved.Text);
        control.Status.Should().Be(HttpStatusCode.OK, "a role that holds view_sensitive can run the query on Secret: " + control.Text);
        filteredControl.Status.Should().Be(HttpStatusCode.OK, "the role that reads Notes can run the filtered query: " + filteredControl.Text);
        datedControl.Status.Should().Be(HttpStatusCode.OK, "the role that reads Day can run the ranged query: " + datedControl.Text);
        foreach (var (refused, role) in new[] { (sensitive, w.Clerk), (filter, titleOnly), (measure, titleOnly), (range, titleOnly), (none, noRule), (oneOfTwo, titleOnly) })
        {
            refused.Status.Should().Be(HttpStatusCode.BadRequest, refused.Text);
            refused.Text.Should().Contain($"the role '{role.Name}' cannot run the saved query");
        }

        sensitive.Text.Should().Contain("Tile 'secrets'").And.Contain("Secret");
        filter.Text.Should().Contain("Tile 'filtered'").And.Contain("Notes");
        measure.Text.Should().Contain("Amount");
        range.Text.Should().Contain("Day");
        none.Text.Should().Contain("no Read rule");
        oneOfTwo.Text.Should().NotContain(w.Clerk.Name, "only the role that cannot run it is named");
    }

    [Fact]
    public async Task Saving_a_dashboard_needs_manage_queries_and_a_list_screen_does_not()
    {
        var w = await _kit.WorldAsync();
        var screensOnly = await _kit.Screens.ManagerAsync(w.Tenant);
        var listSlug = NewSlug();
        (await TrySaveAsync(w.Manager, Screen(listSlug, w.Type.Name, ["Title"], [w.Clerk.Name]))).Status.Should().Be(HttpStatusCode.OK, "the control: a list");

        var present = await TrySaveAsync(screensOnly, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals)]));
        var absent = await TrySaveAsync(screensOnly, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", "no-such-query")]));
        var unrunnable = await TrySaveAsync(screensOnly, Dashboard(NewSlug(), [(await _kit.Screens.RoleAsync(w.Tenant)).Name], [Number("paid", w.Totals)]));
        var list = await TrySaveAsync(screensOnly, Screen(NewSlug(), w.Type.Name, ["Title"], [w.Clerk.Name]));
        var replaced = await ReplaceAsync(screensOnly, listSlug, Dashboard(listSlug, [w.Clerk.Name], [Number("paid", w.Totals)]));
        var full = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals)]));

        present.Status.Should().Be(HttpStatusCode.Forbidden, present.Text);
        present.Text.Should().Contain("manage_queries");
        absent.Status.Should().Be(HttpStatusCode.Forbidden);
        unrunnable.Status.Should().Be(HttpStatusCode.Forbidden);
        Meaning(absent.Text).Should().Be(Meaning(present.Text), "a query that exists and one that does not, or one a role cannot run, are answered by the same words");
        Meaning(unrunnable.Text).Should().Be(Meaning(present.Text));
        present.Text.Should().NotContain(w.Totals).And.NotContain("Amount").And.NotContain(w.Type.Name);
        list.Status.Should().Be(HttpStatusCode.OK, "a list needs manage_screens only: " + list.Text);
        replaced.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a dashboard over a list is still a dashboard save");
        full.Status.Should().Be(HttpStatusCode.OK, full.Text);
    }

    [Fact]
    public async Task A_dashboard_is_replaced_and_deleted_and_deleting_one_needs_manage_screens_only()
    {
        var w = await _kit.WorldAsync();
        var screensOnly = await _kit.Screens.ManagerAsync(w.Tenant);
        var slug = NewSlug();
        (await TrySaveAsync(w.Manager, Dashboard(slug, [w.Clerk.Name], [Number("paid", w.Totals)]))).Status.Should().Be(HttpStatusCode.OK);

        var replaced = await ReplaceAsync(w.Manager, slug, Dashboard(slug, [w.Clerk.Name], [Number("paid", w.Totals), Chart("by-title", w.ByTitle)]));
        var refused = await ReplaceAsync(w.Manager, slug, Dashboard(slug, [w.Clerk.Name], [Number("paid", "no-such-query")]));
        var deleted = await screensOnly.DeleteAsync($"/api/screens/{slug}", Ct);

        replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync(Ct));
        (await BodyAsync(replaced)).GetProperty("tiles").GetArrayLength().Should().Be(2);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the same lookup runs on an update");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_dashboard_counts_in_the_100_screens_a_tenant_holds_and_20_roles_still_apply()
    {
        var w = await _kit.WorldAsync();
        var stored = Enumerable.Range(0, 99).Select(i => new ScreenDefinition
        {
            Id = Guid.NewGuid(), Slug = $"filler-{i}", Title = "Filler", Kind = ScreenKinds.List, ContentType = w.Type.Name,
            Fields = [new ScreenField { Name = "Title" }], RoleIds = [w.Clerk.Id.ToString()],
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        }).ToArray<object>();
        await _kit.Screens.StoreAsync(w.Tenant, stored);

        var hundredth = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals)]));
        var over = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals)]));

        hundredth.Status.Should().Be(HttpStatusCode.OK, hundredth.Text);
        over.Status.Should().Be(HttpStatusCode.Conflict, over.Text);
        over.Text.Should().Contain("at most 100 screens");
    }

    [Fact]
    public async Task A_list_saved_with_tiles_or_parameters_is_accepted_as_before_and_stores_none_of_them()
    {
        var w = await _kit.WorldAsync();
        var (created, updated) = (NewSlug(), NewSlug());
        Dictionary<string, object?> Body(string slug) => new()
        {
            ["slug"] = slug, ["title"] = slug, ["kind"] = "list", ["contentType"] = w.Type.Name, ["fields"] = new[] { new { name = "Title" } },
            ["actions"] = Array.Empty<object>(), ["roles"] = new[] { w.Clerk.Name }, ["order"] = 0,
            ["tiles"] = new[] { Number("paid", w.Totals) }, ["parameters"] = new[] { Day("start") },
        };

        var create = await TrySaveAsync(w.Manager, Body(created));
        (await TrySaveAsync(w.Manager, Body(updated))).Status.Should().Be(HttpStatusCode.OK);
        var replace = await ReplaceAsync(w.Manager, updated, Body(updated));

        create.Status.Should().Be(HttpStatusCode.OK, "master ignored members it did not know, so a list with them saved: " + create.Text);
        replace.StatusCode.Should().Be(HttpStatusCode.OK, await replace.Content.ReadAsStringAsync(Ct));
        var stored = await _kit.Screens.ReadAsync(w.Tenant, s => s.Query<ScreenDefinition>().ToListAsync(Ct));
        stored.Should().HaveCount(2);
        stored.Should().OnlyContain(d => d.Kind == ScreenKinds.List && d.Tiles == null && d.Parameters == null, "nothing of those members is kept");
        (await BodyAsync(replace)).TryGetProperty("tiles", out _).Should().BeFalse("the answer of a list is the one it was");
    }

    [Fact]
    public async Task A_cause_that_does_not_depend_on_the_role_is_reported_once_and_the_other_tiles_are_still_judged()
    {
        var w = await _kit.WorldAsync();
        var roles = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            roles.Add((await _kit.Screens.RoleAsync(w.Tenant, [Reads(w.Type.Name)])).Name);
        }

        var ghost = await _kit.QueryAsync(w.Tenant, "ghost-type", Measures());
        var bySecret = await _kit.QueryAsync(w.Tenant, w.Type.Name, [new QueryMeasure { Fn = "count", As = "n" }], groupBy: "Secret");
        var refused = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), roles.ToArray(), [Number("lost", ghost), Table("secrets", bySecret)]));

        refused.Status.Should().Be(HttpStatusCode.BadRequest, refused.Text);
        System.Text.RegularExpressions.Regex.Matches(refused.Text, "Tile 'lost'").Should().HaveCount(1, "the missing type is one cause for 20 roles");
        System.Text.RegularExpressions.Regex.Matches(refused.Text, "Tile 'secrets': the role '").Should().HaveCount(ScreenLimits.ErrorsReported - 1,
            "no role may group by Secret, and the one line of the first tile leaves room for 19 of the 20 roles under the cap of 20 errors");
    }

    [Fact]
    public async Task The_audit_row_of_a_dashboard_save_holds_the_tile_count_and_no_saved_query()
    {
        var w = await _kit.WorldAsync();
        var slug = NewSlug();

        var saved = await TrySaveAsync(w.Manager, Dashboard(slug, [w.Clerk.Name], [Number("paid", w.Totals), Chart("by-title", w.ByTitle)]));

        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        var rows = await _kit.AuditAsync(w.Tenant);
        var row = rows.Where(e => e.Action == "screen.created").Should().ContainSingle().Subject;
        row.Metadata!["tiles"].ToString().Should().Be("2");
        row.Metadata.Keys.Should().NotContain(k => k.Contains("quer", StringComparison.OrdinalIgnoreCase));
        row.Metadata.Values.Select(v => v?.ToString() ?? "").Should().NotContain(v => v.Contains(w.Totals) || v.Contains(w.ByTitle));
    }

    /// <summary>A value <see cref="SendAsync"/> writes as an array of 200,000 empty objects, far past any limit.</summary>
    private const string Huge = "huge";

    [Theory]
    [InlineData("body", "tiles", "\"x\"", "shape")]
    [InlineData("body", "tiles", "5", "shape")]
    [InlineData("body", "tiles", "true", "shape")]
    [InlineData("body", "tiles", "{}", "shape")]
    [InlineData("body", "tiles", "[1]", "shape")]
    [InlineData("body", "tiles", "[\"x\"]", "shape")]
    [InlineData("body", "tiles", "[[]]", "shape")]
    [InlineData("body", "tiles", "[{\"name\":5}]", "shape")]
    [InlineData("body", "tiles", "[{\"series\":\"x\"}]", "shape")]
    [InlineData("body", "tiles", "[null]", "shape")]
    [InlineData("body", "tiles", "null", "none")]
    [InlineData("body", "tiles", "[]", "none")]
    [InlineData("body", "tiles", Huge, "many")]
    [InlineData("body", "parameters", "\"x\"", "shape")]
    [InlineData("body", "parameters", "{}", "shape")]
    [InlineData("body", "parameters", "[1]", "shape")]
    [InlineData("body", "parameters", "[{\"required\":\"yes\"}]", "shape")]
    [InlineData("body", "parameters", "[{\"choices\":[1]}]", "shape")]
    [InlineData("body", "parameters", "[null]", "shape")]
    [InlineData("body", "parameters", "null", "ok")]
    [InlineData("body", "parameters", "[]", "ok")]
    [InlineData("body", "parameters", Huge, "many")]
    [InlineData("query", "tiles", "x", "ok")]
    [InlineData("query", "parameters", "x", "ok")]
    [InlineData("form", "tiles", "x", "")]
    [InlineData("form", "parameters", "x", "")]
    public async Task A_list_or_form_with_tiles_or_parameters_of_any_shape_saves_as_master_did_and_a_dashboard_refuses_the_shape_by_name(
        string where, string member, string value, string dashboardAnswer)
    {
        var w = await _kit.WorldAsync();
        var extra = (where, member, value);
        var saved = 0;
        foreach (var kind in new[] { ScreenKinds.List, ScreenKinds.Form })
        {
            var (plain, carrying) = (NewSlug(), NewSlug());
            object Body(string slug) => Screen(slug, w.Type.Name, ["Title"], [w.Clerk.Name], kind: kind);
            var plainOnly = (where, member, (string?)null);

            var control = await SendAsync(w.Manager, HttpMethod.Post, "/api/screens", Body(plain), plainOnly);
            var created = await SendAsync(w.Manager, HttpMethod.Post, "/api/screens", Body(carrying), extra);
            var replacedControl = await SendAsync(w.Manager, HttpMethod.Put, $"/api/screens/{carrying}", Body(carrying), plainOnly);
            var replaced = await SendAsync(w.Manager, HttpMethod.Put, $"/api/screens/{carrying}", Body(carrying), extra);

            if (where != "form")
            {
                control.Status.Should().Be(HttpStatusCode.OK, control.Text);
                replacedControl.Status.Should().Be(HttpStatusCode.OK, replacedControl.Text);
            }

            // A form body is compared with the same form without the member, whatever the route answers to a form.
            created.Status.Should().Be(control.Status, $"master skipped '{member}' of any shape on a {kind}: {created.Text}");
            replaced.Status.Should().Be(replacedControl.Status, $"master skipped '{member}' of any shape on a {kind}: {replaced.Text}");
            if (control.Status == HttpStatusCode.OK)
            {
                created.Text.Should().Be(control.Text.Replace(plain, carrying, StringComparison.Ordinal), "the answer is the one the body without the member gets");
                replaced.Text.Should().Be(replacedControl.Text);
                saved += 2;
            }
        }

        var stored = await _kit.Screens.ReadAsync(w.Tenant, s => s.Query<ScreenDefinition>().ToListAsync(Ct));
        stored.Should().HaveCount(saved);
        stored.Should().OnlyContain(d => d.Tiles == null && d.Parameters == null, "nothing of the member is stored");
        if (where == "form")
        {
            return;
        }

        var dashboard = await SendAsync(w.Manager, HttpMethod.Post, "/api/screens",
            Dashboard(NewSlug(), [w.Clerk.Name], [Number("paid", w.Totals)], [Day("start")]), extra);
        var refusal = dashboardAnswer switch
        {
            "shape" => member == "tiles" ? ScreenTileShape.TileShapeMessage : ScreenTileShape.ParameterShapeMessage,
            "none" => "A dashboard needs at least one tile.",
            "many" => member == "tiles"
                ? $"A dashboard takes at most {ScreenLimits.TilesPerDashboard} tiles."
                : $"A dashboard takes at most {ScreenLimits.ParametersPerDashboard} parameters.",
            _ => null,
        };
        if (refusal is null)
        {
            dashboard.Status.Should().Be(HttpStatusCode.OK, "the dashboard's own tiles and parameters are read: " + dashboard.Text);
        }
        else
        {
            dashboard.Status.Should().Be(HttpStatusCode.BadRequest, dashboard.Text);
            dashboard.Text.Should().Contain(refusal);
        }
    }

    [Fact]
    public async Task A_list_and_a_form_are_stored_with_the_members_master_stored_and_read_back_as_before()
    {
        var w = await _kit.WorldAsync();
        var (list, form) = (NewSlug(), NewSlug());
        (await TrySaveAsync(w.Manager, Screen(list, w.Type.Name, ["Title"], [w.Clerk.Name]))).Status.Should().Be(HttpStatusCode.OK);
        (await TrySaveAsync(w.Manager, Screen(form, w.Type.Name, ["Title"], [w.Clerk.Name], kind: "form"))).Status.Should().Be(HttpStatusCode.OK);
        (await ReplaceAsync(w.Manager, form, Screen(form, w.Type.Name, ["Title", "Notes"], [w.Clerk.Name], kind: "form"))).StatusCode.Should().Be(HttpStatusCode.OK);
        var clerk = await _kit.Screens.ClientAsync(w.Tenant, w.Clerk);
        string[] master = ["Id", "Slug", "Title", "Kind", "ContentType", "Fields", "Actions", "RoleIds", "Order", "CreatedAt", "UpdatedAt", "UpdatedBy"];

        foreach (var slug in new[] { list, form })
        {
            var json = await _kit.Screens.ReadAsync(w.Tenant, async s =>
                await s.Json.FindByIdAsync<ScreenDefinition>((await s.Query<ScreenDefinition>().SingleAsync(d => d.Slug == slug, Ct)).Id, Ct));
            using var row = JsonDocument.Parse(json!);
            row.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(master, $"the row of {slug} holds what master stored and nothing more: {json}");

            var answer = await JsonAsync(clerk, $"/api/screens/{slug}");
            answer.TryGetProperty("tiles", out _).Should().BeFalse("a row with neither member reads as a list or form always did");
            answer.GetProperty("parameters").GetArrayLength().Should().Be(0);
        }
    }

    [Fact]
    public async Task A_measure_through_a_reference_is_judged_on_the_type_it_points_to()
    {
        var w = await _kit.WorldAsync();
        var amount = Field("Amount");
        amount.Type = "int";
        var invoice = await _kit.Screens.TypeAsync(w.Tenant, amount);
        var link = Field("Invoice");
        link.Type = "reference";
        link.ReferenceType = invoice.Name;
        var line = await _kit.Screens.TypeAsync(w.Tenant, link);
        var reader = await _kit.Screens.RoleAsync(w.Tenant, [Reads(line.Name), Reads(invoice.Name)]);
        var titleOnly = await _kit.Screens.RoleAsync(w.Tenant, [Reads(line.Name), Reads(invoice.Name, "Title")]);
        var via = await _kit.QueryAsync(w.Tenant, line.Name, [new QueryMeasure { Fn = "sum", Field = "Amount", Via = "Invoice", As = "total" }]);

        var control = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [reader.Name], [Number("paid", via)]));
        var refused = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [titleOnly.Name], [Number("paid", via)]));

        control.Status.Should().Be(HttpStatusCode.OK, "a role that reads Amount on the other type runs the query: " + control.Text);
        refused.Status.Should().Be(HttpStatusCode.BadRequest, refused.Text);
        refused.Text.Should().Contain($"the role '{titleOnly.Name}' cannot run the saved query").And.Contain($"'Amount' is not a field this caller may use in '{invoice.Name}'");
    }

    /// <summary>The tile route refuses a role with no Read rule on the type a measure follows a reference into, so the save does too.</summary>
    [Fact]
    public async Task A_role_with_no_read_rule_on_the_type_a_measure_follows_a_reference_into_refuses_the_save()
    {
        var w = await _kit.WorldAsync();
        var amount = Field("Amount");
        amount.Type = "int";
        var invoice = await _kit.Screens.TypeAsync(w.Tenant, amount);
        var link = Field("Invoice");
        link.Type = "reference";
        link.ReferenceType = invoice.Name;
        var line = await _kit.Screens.TypeAsync(w.Tenant, link);
        var reader = await _kit.Screens.RoleAsync(w.Tenant, [Reads(line.Name), Reads(invoice.Name)]);
        var linesOnly = await _kit.Screens.RoleAsync(w.Tenant, [Reads(line.Name)]);
        var via = await _kit.QueryAsync(w.Tenant, line.Name, [new QueryMeasure { Fn = "sum", Field = "Amount", Via = "Invoice", As = "total" }]);

        var control = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [reader.Name], [Number("paid", via)]));
        var refused = await TrySaveAsync(w.Manager, Dashboard(NewSlug(), [linesOnly.Name], [Number("paid", via)]));

        control.Status.Should().Be(HttpStatusCode.OK, "a role with a Read rule on both types runs the query: " + control.Text);
        refused.Status.Should().Be(HttpStatusCode.BadRequest, refused.Text);
        var errors = JsonDocument.Parse(refused.Text).RootElement.GetProperty("errors").EnumerateArray().ToList();
        errors.Should().HaveCount(1, refused.Text);
        errors[0].GetProperty("name").GetString().Should().Be("tiles");
        errors[0].GetProperty("reason").GetString().Should().Be(
            $"Tile 'paid': the role '{linesOnly.Name}' cannot run the saved query. "
            + $"A measure follows a reference into '{invoice.Name}', and there is no Read rule on it, so it reads nothing there.");
    }

    /// <summary>
    /// Sends a screen as raw JSON, with one member put into the body or the query string as the text given, or as a form
    /// with the member as one more field. A null value sends the same body or form without the member.
    /// </summary>
    private static async Task<(HttpStatusCode Status, string Text)> SendAsync(
        HttpClient client, HttpMethod method, string url, object body, (string Where, string Member, string? Value)? extra)
    {
        var node = JsonSerializer.SerializeToNode(body)!.AsObject();
        HttpContent content;
        if (extra is { Where: "form" } form)
        {
            var fields = node.Select(p => new KeyValuePair<string, string>(p.Key, p.Value is JsonValue v && v.TryGetValue<string>(out var text) ? text : p.Value?.ToJsonString() ?? "")).ToList();
            if (form.Value is not null)
            {
                fields.Add(new(form.Member, form.Value));
            }

            content = new FormUrlEncodedContent(fields);
        }
        else
        {
            if (extra is { Where: "body", Value: { } raw } inBody)
            {
                node[inBody.Member] = JsonNode.Parse(raw == Huge ? "[" + string.Join(",", Enumerable.Repeat("{}", 200_000)) + "]" : raw);
            }
            else if (extra is { Where: "query", Value: { } text } inQuery)
            {
                url += $"?{inQuery.Member}={Uri.EscapeDataString(text)}";
            }

            content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var request = new HttpRequestMessage(method, url) { Content = content };
        var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }
}
