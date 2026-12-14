using System.Text.Json;
using barakoCMS.Features.Config.Test;
using barakoCMS.Features.Config.TestCases;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// The walk that names the saved queries the cases expect, which runs before any rule of the plan has. It is bounded on its
/// own: it reads no more cases than a call runs, leaves out a case that names more queries than a case may, and names each
/// slug once.
/// </summary>
public class ConfigTestQueriesNamedByTests
{
    private static ConfigTestRouteOptions Options(int cases = 25) => new(true, cases, 50, TimeSpan.FromSeconds(20));

    private static object Case(IEnumerable<string> slugs) => new
    {
        when = new { @event = "save", entry = "a", type = "ticket" },
        expect = new { queries = slugs.Select(s => new { query = s, rows = 0 }).ToArray() },
    };

    private static JsonElement Overlay(params (string Key, IEnumerable<string> Slugs)[] cases) =>
        JsonSerializer.SerializeToElement(new { version = 1, tests = cases.ToDictionary(c => c.Key, c => Case(c.Slugs)) });

    [Fact]
    public void The_slugs_are_named_in_the_order_of_the_cases_and_each_once()
    {
        var overlay = Overlay(("a", ["one", "two"]), ("b", ["two", "three"]), ("c", ["one", "four"]));

        ConfigTestQueries.NamedBy(overlay, null, Options()).Should().Equal("one", "two", "three", "four");
    }

    [Fact]
    public void Only_limits_the_cases_that_are_read()
    {
        var overlay = Overlay(("a", ["one"]), ("b", ["two"]), ("c", ["three"]));

        ConfigTestQueries.NamedBy(overlay, ["b"], Options()).Should().Equal("two");
    }

    [Fact]
    public void A_case_that_names_more_queries_than_a_case_may_is_left_out_and_the_walk_goes_on()
    {
        var tooMany = Enumerable.Range(0, TestCaseRules.MaxQueriesPerCase + 1).Select(i => $"big-{i}").ToList();
        var allowed = Enumerable.Range(0, TestCaseRules.MaxQueriesPerCase).Select(i => $"fits-{i}").ToList();
        var overlay = Overlay(("a", tooMany), ("b", allowed));

        ConfigTestQueries.NamedBy(overlay, null, Options()).Should().Equal(allowed, "the plan refuses the first case, so none of its slugs are walked");
    }

    [Fact]
    public void More_cases_than_a_call_runs_name_nothing_since_the_call_is_refused_for_them()
    {
        var overlay = Overlay(("a", ["one"]), ("b", ["two"]), ("c", ["three"]));

        ConfigTestQueries.NamedBy(overlay, null, Options(cases: 2)).Should().BeEmpty();
    }

    [Fact]
    public void A_call_at_the_most_cases_with_the_most_queries_each_names_every_slug_once()
    {
        var cases = Enumerable.Range(0, 25)
            .Select(c => ($"case-{c:00}", (IEnumerable<string>)Enumerable.Range(0, TestCaseRules.MaxQueriesPerCase).Select(q => $"query-{c:00}-{q}").ToList()))
            .ToArray();

        ConfigTestQueries.NamedBy(Overlay(cases), null, Options()).Should().HaveCount(250).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_document_with_no_tests_names_nothing()
    {
        ConfigTestQueries.NamedBy(JsonSerializer.SerializeToElement(new { version = 1 }), null, Options()).Should().BeEmpty();
    }
}
