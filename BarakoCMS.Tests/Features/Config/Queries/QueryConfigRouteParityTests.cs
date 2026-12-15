using System.Net;
using BarakoCMS.Tests.Features.Config.Screens;
using BarakoCMS.Tests.Features.Screens;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Queries.QueryConfigKit;

namespace BarakoCMS.Tests.Features.Config.Queries;

/// <summary>
/// A query the save route refuses is refused by a plan with the same words (#1202). Each case sends the one bad query to both and
/// compares what they say, then sends the query with that one thing put right to both and expects both to take it.
/// </summary>
[Collection("Integration2")]
public class QueryConfigRouteParityTests(IntegrationTestFixture fixture)
{
    private readonly QueryConfigKit _kit = new(fixture);

    public static TheoryData<string> Cases() =>
    [
        "no-name", "bad-slug", "text-and-parts", "text-that-does-not-read", "unknown-type", "unknown-field", "aggregate-with-fields",
        "aggregate-with-sort", "aggregate-with-limit", "range-without-measure", "grouping-without-measure", "null-filter",
        "measure-over-unknown-field", "without-on-aggregate", "empty-field-name",
    ];

    private sealed record Case(Dictionary<string, object?> Bad, Dictionary<string, object?> Good, string? BadSlug = null);

    private static Dictionary<string, object?> With(Dictionary<string, object?> body, string key, object? value) => new(body) { [key] = value };

    private static Case Build(string name, string type)
    {
        var rows = Rows(type);
        var totals = Totals(type);
        return name switch
        {
            "no-name" => new(With(rows, "name", "   "), rows),
            "bad-slug" => new(rows, rows, "Bad Slug!"),
            "text-and-parts" => new(
                new() { ["name"] = "Both", ["text"] = $"from {type} select Title", ["fields"] = new[] { "Title" } },
                new() { ["name"] = "Text", ["text"] = $"from {type} select Title" }),
            "text-that-does-not-read" => new(new() { ["name"] = "Bad", ["text"] = "from" }, new() { ["name"] = "Text", ["text"] = $"from {type} select Title" }),
            "unknown-type" => new(With(rows, "contentType", "ghost-type"), rows),
            "unknown-field" => new(With(rows, "fields", new[] { "Title", "Nope" }), rows),
            "aggregate-with-fields" => new(With(totals, "fields", new[] { "Title" }), totals),
            "aggregate-with-sort" => new(With(totals, "sortField", "Title"), totals),
            "aggregate-with-limit" => new(With(totals, "limit", 5), totals),
            "range-without-measure" => new(With(rows, "range", new { field = "Title", relative = "thisMonth" }), rows),
            "grouping-without-measure" => new(With(rows, "groupBy", new[] { new { field = "Title" } }), rows),
            "null-filter" => new(With(rows, "filters", new object?[] { null }), rows),
            "measure-over-unknown-field" => new(With(totals, "measures", new[] { new { fn = "sum", field = "Nope", @as = "total" } }), totals),
            "without-on-aggregate" => new(With(totals, "without", new { contentType = type, field = "Title", filters = Array.Empty<object>() }), totals),
            "empty-field-name" => new(With(rows, "fields", new[] { " " }), rows),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such case"),
        };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Every_refusal_of_the_save_route_is_the_plans_refusal_with_the_same_text(string name)
    {
        var w = await _kit.WorldAsync();
        var query = Build(name, w.Type.Name);
        var (badSlug, goodSlug) = (query.BadSlug ?? Slug("par"), Slug("par"));
        if (query.BadSlug is null)
        {
            goodSlug = badSlug;
        }

        var route = await SaveAsync(w.Admin, ForRoute(badSlug, query.Bad));
        var routeBody = await ScreenKit.BodyAsync(route);
        var (planned, plan) = await PlanAsync(w.Admin, new { version = 1, queries = new Dictionary<string, object> { [badSlug] = query.Bad } });

        route.StatusCode.Should().Be(HttpStatusCode.BadRequest, routeBody.ToString());
        planned.StatusCode.Should().Be(HttpStatusCode.OK, "a plan answers 200 and names a section's errors in the section");
        var onRoute = RouteReasons(routeBody);
        onRoute.Should().NotBeEmpty();
        ScreenConfigKit.Lines(plan, "errors", "queries").Should().Equal(onRoute.Select(r => $"'{badSlug}': {r}"), "the plan says what the route says, word for word");

        var saved = await SaveAsync(w.Admin, ForRoute(goodSlug, query.Good));
        var (control, controlPlan) = await PlanAsync(w.Admin, new { version = 1, queries = new Dictionary<string, object> { [goodSlug] = query.Good } });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        control.StatusCode.Should().Be(HttpStatusCode.OK, controlPlan.ToString());
        ScreenConfigKit.Sections(controlPlan).Should().Contain("queries", "the plan looked at queries");
        ScreenConfigKit.Lines(controlPlan, "errors", "queries").Should().BeEmpty("the control: with the one thing put right, the plan takes the query");
    }
}
