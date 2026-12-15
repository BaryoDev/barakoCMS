using System.Net;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config.Screens;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Queries.QueryConfigKit;

namespace BarakoCMS.Tests.Features.Config.Queries;

/// <summary>
/// What bounds the <c>queries</c> section and what an apply does when the tenant moved since the plan (#1202): the count an
/// apply takes, the errors a plan lists, two applies of one slug, a plan applied after a save or a delete, and what a
/// person who may read fewer fields than the query names is told.
/// </summary>
[Collection("Integration2")]
public class QueryConfigCostTests(IntegrationTestFixture fixture)
{
    private readonly QueryConfigKit _kit = new(fixture);

    private static string[] QueryErrors(JsonElement plan) => ScreenConfigKit.Lines(plan, "errors", "queries");

    private static Dictionary<string, object> Blanks(int count) =>
        new()
        {
            ["version"] = 1,
            ["queries"] = Enumerable.Range(0, count).ToDictionary(i => $"q{i:0000}", _ => (object)new Dictionary<string, object?> { ["name"] = " " }),
        };

    private static Dictionary<string, JsonElement> Desired(string slug, Dictionary<string, object?> body) =>
        new() { [slug] = JsonSerializer.SerializeToElement(body) };

    [Fact]
    public async Task A_document_of_501_queries_is_refused_before_any_is_read_and_500_are_checked_one_by_one()
    {
        var w = await _kit.WorldAsync();

        var (over, overPlan) = await PlanAsync(w.Admin, Blanks(501));
        var (exactly, exactlyPlan) = await PlanAsync(w.Admin, Blanks(500));

        over.StatusCode.Should().Be(HttpStatusCode.OK);
        QueryErrors(overPlan).Should().Equal(["The document holds 501 saved queries, and an apply takes at most 500."]);
        exactly.StatusCode.Should().Be(HttpStatusCode.OK);
        QueryErrors(exactlyPlan).Should().NotContain(e => e.Contains("takes at most", StringComparison.Ordinal), "the control: 500 get as far as the checks");
        QueryErrors(exactlyPlan).Should().HaveCountGreaterThan(1);
    }

    [Fact]
    public async Task A_plan_lists_100_errors_and_counts_the_queries_it_did_not_check()
    {
        var w = await _kit.WorldAsync();

        var (_, plan) = await PlanAsync(w.Admin, Blanks(103));

        var lines = QueryErrors(plan);
        lines.Should().HaveCount(101);
        lines.Take(100).Should().OnlyContain(l => l.StartsWith("'q", StringComparison.Ordinal) && l.EndsWith("Name is required.", StringComparison.Ordinal));
        lines[100].Should().Be("3 more queries are not checked, since the errors above fill the list.");
    }

    [Fact]
    public async Task Two_applies_of_one_new_slug_at_once_store_one_query_and_the_one_that_lost_is_told_to_plan_again()
    {
        var w = await _kit.WorldAsync();
        var slug = Slug("par");
        var document = Document((slug, Rows(w.Type.Name)));

        var both = await Task.WhenAll(ApplyAsync(w.Admin, document), ApplyAsync(w.Admin, document));

        both.Select(r => (int)r.Response.StatusCode).Should().OnlyContain(c => c == 200 || c == 400, "a lost race is a refusal, never a fault");
        both.Count(r => r.Response.StatusCode == HttpStatusCode.OK).Should().BeGreaterThanOrEqualTo(1);
        foreach (var lost in both.Where(r => r.Response.StatusCode != HttpStatusCode.OK))
        {
            lost.Body.ToString().Should().Contain("saved since this was planned");
        }

        (await _kit.StoredAsync(w.Tenant)).Should().ContainSingle().Which.Slug.Should().Be(slug);
    }

    [Fact]
    public async Task A_plan_applied_after_the_slug_was_saved_stores_nothing_and_says_so()
    {
        var w = await _kit.WorldAsync();
        var slug = Slug("late");
        using var scope = _kit.Config.ScopeFor(w.Tenant);
        var provider = scope.ServiceProvider.GetServices<IConfigProvider>().Single(p => p.Section == "queries");
        var caller = ConfigCaller.ForUser(await _kit.Config.PersonAsync(w.Tenant));
        var plan = await provider.PlanAsync(Desired(slug, Rows(w.Type.Name, "From the plan")), caller, Ct);
        await SaveOkAsync(w.Admin, slug, Rows(w.Type.Name, "By the route"));

        var errors = await provider.ApplyAsync(plan, caller, Ct);

        plan.Changes.Should().ContainSingle().Which.Kind.Should().Be(ConfigChangeKind.Create);
        errors.Should().Equal([$"'{slug}': a query with this slug was saved since this was planned. Plan again."]);
        (await _kit.StoredAsync(w.Tenant)).Should().ContainSingle().Which.Name.Should().Be("By the route");
    }

    [Fact]
    public async Task A_plan_applied_after_the_query_was_deleted_stores_nothing_and_says_so()
    {
        var w = await _kit.WorldAsync();
        var slug = Slug("gone");
        await SaveOkAsync(w.Admin, slug, Rows(w.Type.Name, "Before"));
        using var scope = _kit.Config.ScopeFor(w.Tenant);
        var provider = scope.ServiceProvider.GetServices<IConfigProvider>().Single(p => p.Section == "queries");
        var caller = ConfigCaller.ForUser(await _kit.Config.PersonAsync(w.Tenant));
        var plan = await provider.PlanAsync(Desired(slug, Rows(w.Type.Name, "After")), caller, Ct);
        (await w.Admin.DeleteAsync($"/api/queries/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var errors = await provider.ApplyAsync(plan, caller, Ct);

        plan.Changes.Should().ContainSingle().Which.Kind.Should().Be(ConfigChangeKind.Change);
        errors.Should().Equal([$"'{slug}': the query was deleted since this was planned. Plan again."]);
        (await _kit.StoredAsync(w.Tenant)).Should().ContainSingle().Which.Name.Should().Be("Before");
    }

    [Fact]
    public async Task A_person_who_may_read_one_field_is_refused_a_query_that_names_another_when_it_takes_a_parameter_and_not_otherwise()
    {
        var w = await _kit.WorldAsync();
        var (withParam, plain) = (Slug("prm"), Slug("pln"));
        var clerk = await _kit.Config.Screens.RoleAsync(
            w.Tenant, [ScreenKit.Reads(w.Type.Name, "Title")], SystemCapabilities.ManageQueries);
        var person = ConfigCaller.ForUser(await _kit.Config.PersonAsync(w.Tenant, clerk.Id));
        var named = Rows(w.Type.Name, "Both fields", ["Title", "Notes"]);
        var taking = new Dictionary<string, object?>(named) { ["filters"] = new[] { new { field = "Title", op = "eq", param = "id" } } };
        using var scope = _kit.Config.ScopeFor(w.Tenant);
        var provider = scope.ServiceProvider.GetServices<IConfigProvider>().Single(p => p.Section == "queries");

        var parameterised = await provider.PlanAsync(Desired(withParam, taking), person, Ct);
        var literal = await provider.PlanAsync(Desired(plain, named), person, Ct);

        parameterised.Errors.Should().ContainSingle().Which.Should().StartWith($"'{withParam}': ", "a query that takes a parameter is judged for the person who saves it");
        parameterised.Changes.Should().BeEmpty();
        literal.Errors.Should().BeEmpty("a query with nothing to bind is judged against the schema alone, as the route does");
        literal.Changes.Should().ContainSingle();
    }

    [Fact]
    public async Task A_refusal_that_lists_every_field_of_a_wide_type_is_shown_whole_as_the_route_says_it()
    {
        var tenant = await _kit.Config.Screens.TenantAsync();
        var admin = await _kit.Config.Callers.SuperAdminAsync(tenant);
        var type = await _kit.Config.Screens.TypeAsync(tenant, [.. Enumerable.Range(0, 30).Select(i => ScreenKit.Field($"Wide_field_number_{i:00}"))]);
        var slug = Slug("wide");
        var body = Rows(type.Name, "Wide", ["Title", "Nope"]);

        var route = await SaveAsync(admin, ForRoute(slug, body));
        var routeReasons = RouteReasons(await ScreenKit.BodyAsync(route));
        var (_, plan) = await PlanAsync(admin, Document((slug, body)));

        route.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        routeReasons.Should().ContainSingle().Which.Length.Should().BeGreaterThan(300, "the control: the route's sentence is longer than the plan used to allow");
        QueryErrors(plan).Should().Equal(routeReasons.Select(r => $"'{slug}': {r}"));
    }
}
