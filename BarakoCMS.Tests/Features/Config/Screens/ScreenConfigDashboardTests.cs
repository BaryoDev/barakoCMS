using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BarakoCMS.Tests.Features.Screens;
using BarakoCMS.Tests.Features.Screens.Dashboards;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Features.Screens;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>A dashboard in the <c>screens</c> section of a config document: export, plan and apply (#1202).</summary>
[Collection("Integration1")]
public partial class ScreenConfigDashboardTests(IntegrationTestFixture fixture)
{
    private readonly ScreenConfigKit _kit = new(fixture);
    private readonly DashboardKit _dash = new(fixture);

    [GeneratedRegex(@"^'(?<key>.*?)': (?<name>[A-Za-z]+): (?<reason>.*)$", RegexOptions.Singleline)]
    private static partial Regex PlanLine();

    private sealed record Queries(string Totals, string ByTitle, string Rows);

    private async Task<Queries> QueriesAsync(World w)
    {
        List<QueryMeasure> count = [new QueryMeasure { Fn = "count", As = "n" }];
        return new Queries(
            await _dash.QueryAsync(w.Tenant, w.Type.Name, count),
            await _dash.QueryAsync(w.Tenant, w.Type.Name, count, groupBy: "Title"),
            await _dash.QueryAsync(w.Tenant, w.Type.Name, null));
    }

    private static Dictionary<string, object?> Sales(World w, Queries q, object[]? tiles = null, object[]? parameters = null) => new()
    {
        ["title"] = "Sales",
        ["kind"] = "dashboard",
        ["roles"] = new[] { w.Clerk.Name },
        ["order"] = 0,
        ["parameters"] = parameters ?? [DashboardKit.Day("start", required: true), DashboardKit.Day("end", "2026-12-31")],
        ["tiles"] = tiles ?? [DashboardKit.Number("paid", q.Totals, "n", unit: "PHP"), DashboardKit.Chart("by-title", q.ByTitle, seriesUnit: "PHP")],
    };

    private static object Doc(string slug, Dictionary<string, object?> body) =>
        new { version = 1, screens = new Dictionary<string, object> { [slug] = body } };

    private static async Task SaveByRouteAsync(World w, string slug, Dictionary<string, object?> body)
    {
        var response = await ScreenKit.SaveAsync(w.Admin, ForRoute(slug, body));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_dashboard_exports_and_the_export_applied_back_plans_nothing()
    {
        var w = await _kit.WorldAsync();
        var q = await QueriesAsync(w);
        var (listSlug, dashSlug) = (ScreenKit.Slug("lst"), ScreenKit.Slug("dsh"));
        await SaveByRouteAsync(w, listSlug, Body(w.Type.Name, ["Title"], [w.Clerk.Name]));
        await SaveByRouteAsync(w, dashSlug, Sales(w, q));

        var (_, export) = await ExportAsync(w.Admin, "screens");
        var screens = export.GetProperty("screens");
        var (_, same) = await PlanAsync(w.Admin, new { version = 1, screens });
        var edited = JsonNode.Parse(screens.GetRawText())!;
        edited[dashSlug]!["tiles"]![0]!["title"] = "Changed";
        var (_, tileEdit) = await PlanAsync(w.Admin, new { version = 1, screens = edited });
        edited = JsonNode.Parse(screens.GetRawText())!;
        edited[dashSlug]!["parameters"]![1]!["default"] = "2027-01-01";
        var (_, parameterEdit) = await PlanAsync(w.Admin, new { version = 1, screens = edited });

        screens.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(listSlug, dashSlug);
        var dashboard = screens.GetProperty(dashSlug);
        dashboard.GetProperty("tiles").GetArrayLength().Should().Be(2);
        dashboard.GetProperty("parameters").GetArrayLength().Should().Be(2);
        dashboard.GetProperty("tiles")[0].GetProperty("unit").GetString().Should().Be("PHP");
        dashboard.GetProperty("tiles")[1].GetProperty("series")[0].GetProperty("unit").GetString().Should().Be("PHP");
        dashboard.GetProperty("parameters")[0].GetProperty("required").GetBoolean().Should().BeTrue();
        dashboard.TryGetProperty("contentType", out _).Should().BeFalse("a dashboard has no content type to write");
        screens.GetProperty(listSlug).TryGetProperty("tiles", out _).Should().BeFalse();
        Errors(same).Should().BeEmpty();
        Changes(same).Should().BeEmpty("an export applied back is what is stored");
        Changes(tileEdit).Should().Equal($"screens/{dashSlug} change");
        Changes(parameterEdit).Should().Equal($"screens/{dashSlug} change");
    }

    [Fact]
    public async Task Existing_list_and_form_documents_plan_and_export_as_before()
    {
        var w = await _kit.WorldAsync();
        var (listSlug, formSlug) = (ScreenKit.Slug("lst"), ScreenKit.Slug("frm"));
        await SaveByRouteAsync(w, listSlug, Body(w.Type.Name, ["Title", "Notes"], [w.Clerk.Name], title: "A screen"));
        await SaveByRouteAsync(w, formSlug, Body(w.Type.Name, ["Title"], [w.Clerk.Name], kind: "form", order: 2, title: "A form"));

        var (_, export) = await ExportAsync(w.Admin, "screens");
        var screens = export.GetProperty("screens");
        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens });

        screens.GetProperty(listSlug).GetRawText().Should().Be(
            $$"""{"title":"A screen","kind":"list","contentType":"{{w.Type.Name}}","fields":[{"name":"Title"},{"name":"Notes"}],"actions":[],"roles":["{{w.Clerk.Name}}"],"order":0}""");
        screens.GetProperty(formSlug).GetRawText().Should().Be(
            $$"""{"title":"A form","kind":"form","contentType":"{{w.Type.Name}}","fields":[{"name":"Title"}],"actions":[],"roles":["{{w.Clerk.Name}}"],"order":2}""");
        Changes(plan).Should().BeEmpty();
    }

    public static TheoryData<string> Cases() =>
    [
        "no-tiles", "13-tiles", "repeated-tile", "number-with-chart-type", "missing-measure", "grouped-number", "missing-query",
        "rows-query", "unbound-range", "reserved-parameter", "9-parameters", "choices", "content-type-named", "role-cannot-run",
        "unknown-role",
    ];

    private async Task<(Dictionary<string, object?> Bad, Dictionary<string, object?> Good)> BuildAsync(string name, World w, Queries q)
    {
        Dictionary<string, object?> With(string key, object? value)
        {
            var body = Sales(w, q);
            body[key] = value;
            return body;
        }

        object One(string query, string measure = "n", string? bind = null) => DashboardKit.Number("paid", query, measure, bind);
        var good = Sales(w, q);
        var noRule = await _kit.Screens.RoleAsync(w.Tenant);
        return name switch
        {
            "no-tiles" => (With("tiles", Array.Empty<object>()), good),
            "13-tiles" => (With("tiles", Enumerable.Range(0, 13).Select(i => DashboardKit.Number($"t{i}", q.Totals, "n")).ToArray()), good),
            "repeated-tile" => (With("tiles", new[] { One(q.Totals), One(q.Totals) }), good),
            "number-with-chart-type" => (With("tiles", new object[] { new { name = "paid", kind = "number", title = "Paid", query = q.Totals, measure = "n", chartType = "bar" } }), good),
            "missing-measure" => (With("tiles", new[] { One(q.Totals, "nope") }), good),
            "grouped-number" => (With("tiles", new[] { One(q.ByTitle) }), good),
            "missing-query" => (With("tiles", new[] { One("no-such-query") }), good),
            "rows-query" => (With("tiles", new[] { One(q.Rows) }), good),
            "unbound-range" => (With("tiles", new[] { One(q.Totals, bind: "start") }), good),
            "reserved-parameter" => (With("parameters", new[] { DashboardKit.Day("page") }), good),
            "9-parameters" => (With("parameters", Enumerable.Range(0, 9).Select(i => DashboardKit.Day($"p{i}")).ToArray()), good),
            "choices" => (With("parameters", new object[] { new { name = "start", type = "date", choices = new[] { new { value = "2026-01-01", label = "x" } } } }), good),
            "content-type-named" => (With("contentType", w.Type.Name), good),
            "role-cannot-run" => (With("roles", new[] { noRule.Name }), good),
            "unknown-role" => (With("roles", new[] { "No such role" }), good),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such case"),
        };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_dashboard_refusal_is_the_routes_refusal_with_the_same_words(string name)
    {
        var w = await _kit.WorldAsync();
        var (bad, good) = await BuildAsync(name, w, await QueriesAsync(w));
        var slug = ScreenKit.Slug("par");

        var route = await ScreenKit.SaveAsync(w.Admin, ForRoute(slug, bad));
        var routeBody = await ScreenKit.BodyAsync(route);
        var (_, plan) = await PlanAsync(w.Admin, Doc(slug, bad));

        route.StatusCode.Should().Be(HttpStatusCode.BadRequest, routeBody.ToString());
        var onRoute = routeBody.GetProperty("errors").EnumerateArray()
            .Select(e => (e.GetProperty("name").GetString()!.ToLowerInvariant(), e.GetProperty("reason").GetString()!)).ToList();
        var onPlan = Errors(plan).Select(line =>
        {
            var match = PlanLine().Match(line);
            match.Success.Should().BeTrue($"a plan error reads 'key': property: message, and this reads: {line}");
            return (match.Groups["name"].Value.ToLowerInvariant(), match.Groups["reason"].Value);
        }).ToList();
        onRoute.Should().NotBeEmpty();
        onPlan.Should().BeEquivalentTo(onRoute, "the plan says what the route says, word for word");

        var saved = await ScreenKit.SaveAsync(w.Admin, ForRoute(slug, good));
        var (_, control) = await PlanAsync(w.Admin, Doc(slug, good));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        Errors(control).Should().BeEmpty("the control: with the one thing put right, the plan takes the screen");
    }

    [Fact]
    public async Task A_document_with_a_dashboard_is_refused_without_manage_queries_and_a_list_only_document_is_not()
    {
        var w = await _kit.WorldAsync();
        var q = await QueriesAsync(w);
        var screensOnly = await _kit.Screens.ClientAsync(w.Tenant, await _kit.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageConfig, SystemCapabilities.ManageScreens));
        var both = await _kit.Screens.ClientAsync(w.Tenant, await _kit.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageConfig, SystemCapabilities.ManageScreens, SystemCapabilities.ManageQueries));
        var slug = ScreenKit.Slug("dsh");
        var present = Doc(slug, Sales(w, q));
        var absent = Doc(slug, Sales(w, q, [DashboardKit.Number("paid", "no-such-query", "n")]));
        var listOnly = Doc(slug, Body(w.Type.Name, ["Title"], [w.Clerk.Name]));

        var (_, withQuery) = await PlanAsync(screensOnly, present);
        var (_, withoutQuery) = await PlanAsync(screensOnly, absent);
        var (applied, _) = await ApplyAsync(screensOnly, present);
        var (_, list) = await PlanAsync(screensOnly, listOnly);
        var (_, allowed) = await PlanAsync(both, present);

        Lines(withQuery, "refusals").Should().Equal(ScreenSave.QueriesMessage);
        Lines(withoutQuery, "refusals").Should().Equal(Lines(withQuery, "refusals"), "a query that exists and one that does not are answered alike");
        Errors(withoutQuery).Should().BeEmpty();
        applied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty("nothing was written");
        Lines(list, "refusals").Should().BeEmpty();
        Changes(list).Should().Equal($"screens/{slug} create");
        Lines(allowed, "refusals").Should().BeEmpty();
        Changes(allowed).Should().Equal($"screens/{slug} create");
    }

    [Fact]
    public async Task A_tile_in_a_document_may_name_a_query_only_if_it_exists_and_the_plan_says_which()
    {
        var w = await _kit.WorldAsync();
        var q = await QueriesAsync(w);
        var slug = ScreenKit.Slug("dsh");
        var missing = Sales(w, q, [DashboardKit.Number("paid", "no-such-query", "n")]);

        var (_, refused) = await PlanAsync(w.Admin, Doc(slug, missing));
        var (_, planned) = await PlanAsync(w.Admin, Doc(slug, Sales(w, q)));
        var (applied, _) = await ApplyAsync(w.Admin, Doc(slug, Sales(w, q)));

        Errors(refused).Should().Equal($"'{slug}': tiles: Tile 'paid': no saved query 'no-such-query' exists in this tenant.");
        Changes(planned).Should().Equal($"screens/{slug} create");
        applied.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = (await _kit.StoredAsync(w.Tenant)).Single();
        stored.Kind.Should().Be("dashboard");
        stored.ContentType.Should().BeEmpty();
        stored.Tiles!.Select(t => t.Name).Should().Equal("paid", "by-title");
        stored.Parameters!.Select(p => p.Name).Should().Equal("start", "end");
        (await _kit.AuditAsync(w.Tenant)).Single().Metadata!["tiles"].ToString().Should().Be("2");
    }

    [Fact]
    public async Task A_list_with_tiles_or_parameters_is_refused_by_a_plan_as_master_did_and_with_empty_arrays_it_is_not()
    {
        var w = await _kit.WorldAsync();
        var q = await QueriesAsync(w);
        var (withTiles, withParameters, empty) = (ScreenKit.Slug("lt"), ScreenKit.Slug("lp"), ScreenKit.Slug("le"));
        var list = Body(w.Type.Name, ["Title"], [w.Clerk.Name]);
        var document = new
        {
            version = 1,
            screens = new Dictionary<string, object>
            {
                [withTiles] = list.With("tiles", new[] { DashboardKit.Number("paid", q.Totals, "n") }),
                [withParameters] = list.With("parameters", new[] { DashboardKit.Day("start") }),
                [empty] = list.With("tiles", Array.Empty<object>()).With("parameters", Array.Empty<object>()),
            },
        };

        var (_, plan) = await PlanAsync(w.Admin, document);

        Errors(plan).Should().BeEquivalentTo(
            [$"'{withTiles}': tiles: a screen has no such property.", $"'{withParameters}': parameters: a screen has no such property."],
            "master's strict reader said exactly this for a member a screen did not have, and the screen with empty arrays has no error");
    }

    [Fact]
    public async Task An_apply_refuses_a_dashboard_without_manage_queries_with_the_routes_words_and_writes_nothing()
    {
        var w = await _kit.WorldAsync();
        var q = await QueriesAsync(w);
        var slug = ScreenKit.Slug("dsh");
        var screensOnly = await _kit.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageScreens);
        var client = await _kit.Screens.ClientAsync(w.Tenant, screensOnly);
        using var scope = _kit.ScopeFor(w.Tenant);
        var provider = scope.ServiceProvider.GetServices<IConfigProvider>().OfType<ScreenConfigProvider>().Single();
        var holder = ConfigCaller.ForUser(await _kit.PersonAsync(w.Tenant));
        var lacking = ConfigCaller.ForUser(await _kit.PersonAsync(w.Tenant, screensOnly.Id));
        var asked = new Dictionary<string, JsonElement> { [slug] = Json(Sales(w, q)) };
        var plan = await provider.PlanAsync(asked, holder, Ct);

        var refused = await provider.ApplyAsync(plan, lacking, Ct);
        var route = await ScreenKit.SaveAsync(client, ForRoute(slug, Sales(w, q)));

        plan.Changes.Should().ContainSingle().Which.Key.Should().Be(slug);
        refused.Should().Equal(ScreenSave.QueriesMessage);
        route.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await route.Content.ReadAsStringAsync(Ct)).Should().Contain(ScreenSave.QueriesMessage, "the route says what the apply says");
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty("no screen was written");
        (await _kit.AuditAsync(w.Tenant)).Should().BeEmpty("and no audit row");
        var (control, _) = await ApplyAsync(w.Admin, Doc(slug, Sales(w, q)));
        control.StatusCode.Should().Be(HttpStatusCode.OK, "the control: a caller who holds both writes it");
        (await _kit.StoredAsync(w.Tenant)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_document_of_lists_and_forms_applies_for_a_caller_without_manage_queries_as_it_did_before()
    {
        var w = await _kit.WorldAsync();
        var (listSlug, formSlug) = (ScreenKit.Slug("lst"), ScreenKit.Slug("frm"));
        var screensOnly = await _kit.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageScreens);
        var document = Json(Document(
            (listSlug, Body(w.Type.Name, ["Title", "Notes"], [w.Clerk.Name], title: "A screen")),
            (formSlug, Body(w.Type.Name, ["Title"], [w.Clerk.Name], kind: "form", order: 2, title: "A form"))));
        using var scope = _kit.ScopeFor(w.Tenant);
        var engine = scope.ServiceProvider.GetRequiredService<ConfigEngine>();
        var holder = ConfigCaller.ForUser(await _kit.PersonAsync(w.Tenant, screensOnly.Id));

        var applied = await engine.RunAsync(document, holder, apply: true, allowDestructive: false, Ct);
        var (_, export) = await ExportAsync(w.Admin, "screens");

        applied.StatusCode.Should().Be(200);
        applied.Response.Refusals.Should().BeEmpty();
        applied.Response.Sections.Should().ContainSingle(s => s.Section == "screens").Which.Errors.Should().BeEmpty();
        var screens = export.GetProperty("screens");
        screens.GetProperty(listSlug).GetRawText().Should().Be(
            $$"""{"title":"A screen","kind":"list","contentType":"{{w.Type.Name}}","fields":[{"name":"Title"},{"name":"Notes"}],"actions":[],"roles":["{{w.Clerk.Name}}"],"order":0}""");
        screens.GetProperty(formSlug).GetRawText().Should().Be(
            $$"""{"title":"A form","kind":"form","contentType":"{{w.Type.Name}}","fields":[{"name":"Title"}],"actions":[],"roles":["{{w.Clerk.Name}}"],"order":2}""");
        var stored = await _kit.StoredAsync(w.Tenant);
        stored.Select(s => s.Slug).Should().BeEquivalentTo(listSlug, formSlug);
        stored.Should().OnlyContain(s => s.Tiles == null && s.Parameters == null);
        (await _kit.AuditAsync(w.Tenant)).Select(e => e.Action).Should().Equal("screen.created", "screen.created");
    }

    [Fact]
    public async Task Screens_of_two_tenants_with_one_slug_and_one_query_slug_never_mix()
    {
        var (a, b) = (await _kit.WorldAsync(), await _kit.WorldAsync());
        List<QueryMeasure> count = [new QueryMeasure { Fn = "count", As = "n" }];
        var (qa, qb) = (await _dash.QueryAsync(a.Tenant, a.Type.Name, count, slug: "one-query-slug"), await _dash.QueryAsync(b.Tenant, b.Type.Name, count, slug: "one-query-slug"));
        var slug = ScreenKit.Slug("dsh");
        Dictionary<string, object?> Of(World w, string title) => new(Sales(w, new Queries(qa, qa, qa), [DashboardKit.Number("paid", qa, "n")], [])) { ["title"] = title };

        var (appliedA, _) = await ApplyAsync(a.Admin, Doc(slug, Of(a, "From A")));
        var (appliedB, _) = await ApplyAsync(b.Admin, Doc(slug, Of(b, "From B")));

        qb.Should().Be(qa);
        appliedA.StatusCode.Should().Be(HttpStatusCode.OK);
        appliedB.StatusCode.Should().Be(HttpStatusCode.OK);
        (await _kit.StoredAsync(a.Tenant)).Single().Title.Should().Be("From A");
        (await _kit.StoredAsync(b.Tenant)).Single().Title.Should().Be("From B");
        (await _kit.StoredAsync(b.Tenant)).Single().RoleIds.Should().Equal(b.Clerk.Id.ToString());
    }

    [Fact]
    public async Task A_row_stored_before_dashboards_is_served_exported_planned_and_saved_again_as_on_master()
    {
        var w = await _kit.WorldAsync();
        var (slug, twin) = (ScreenKit.Slug("old"), ScreenKit.Slug("twin"));
        var old = await _kit.StoreScreenAsync(w.Tenant, slug, w.Type.Name, ["Title"], [w.Clerk.Id], title: "A screen");
        (await ScreenKit.SaveAsync(w.Admin, ScreenKit.Screen(twin, w.Type.Name, ["Title"], [w.Clerk.Name], title: "A screen"))).StatusCode.Should().Be(HttpStatusCode.OK);
        string[] master = ["Id", "Slug", "Title", "Kind", "ContentType", "Fields", "Actions", "RoleIds", "Order", "CreatedAt", "UpdatedAt", "UpdatedBy"];
        async Task<List<string>> KeysAsync()
        {
            var json = await _kit.Callers.InTenantAsync(w.Tenant, s => s.Json.FindByIdAsync<ScreenDefinition>(old.Id, Ct));
            using var row = JsonDocument.Parse(json!);
            return [.. row.RootElement.EnumerateObject().Select(p => p.Name)];
        }

        (await KeysAsync()).Should().BeEquivalentTo(master, "the row is stored as master stored it");
        var clerk = await _dash.Screens.ClientAsync(w.Tenant, w.Clerk);
        var served = await DashboardKit.JsonAsync(clerk, $"/api/screens/{slug}");
        var twinServed = await DashboardKit.JsonAsync(clerk, $"/api/screens/{twin}");
        served.TryGetProperty("tiles", out _).Should().BeFalse();
        served.GetProperty("parameters").GetArrayLength().Should().Be(0);
        served.GetRawText().Should().Be(twinServed.GetRawText().Replace(twin, slug, StringComparison.Ordinal)
            .Replace($"\"order\":{twinServed.GetProperty("order").GetInt32()}", $"\"order\":{served.GetProperty("order").GetInt32()}", StringComparison.Ordinal),
            "the old row is served as a list saved through the route is");

        var (_, export) = await ExportAsync(w.Admin, "screens");
        var screens = export.GetProperty("screens");
        screens.GetProperty(slug).GetRawText().Should().Be(
            $$"""{"title":"A screen","kind":"list","contentType":"{{w.Type.Name}}","fields":[{"name":"Title"}],"actions":[],"roles":["{{w.Clerk.Name}}"],"order":0}""");
        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens });
        Errors(plan).Should().BeEmpty();
        Changes(plan).Should().BeEmpty("an old row with no tiles member is the same as a document with none");

        var saved = await ScreenKit.ReplaceAsync(w.Admin, slug, ScreenKit.Screen(slug, w.Type.Name, ["Title"], [w.Clerk.Name], title: "A screen"));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        (await KeysAsync()).Should().BeEquivalentTo(master, "saving the row again writes no new member");
    }
}

internal static class BodyExtensions
{
    public static Dictionary<string, object?> With(this Dictionary<string, object?> body, string key, object? value)
    {
        var copy = new Dictionary<string, object?>(body) { [key] = value };
        return copy;
    }
}
